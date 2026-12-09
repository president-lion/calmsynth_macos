//! The link to the controller: a thread of the plugin's own, which connects to the controller's
//! socket, tries again once a second while it cannot, and carries requests to the editing side
//! and the patch back. It is never the audio thread, and it takes the editing side's lock only
//! for as long as a request takes.

use std::io::{ErrorKind, Read, Write};
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use calmsynth_engine::{ModuleId, Reading};
use calmsynth_patchfile::SavedPatch;
use calmsynth_protocol::{self as protocol, Frames, FromController, FromPlugin};
use clack_plugin::host::HostSharedHandle;
use calmsynth_protocol::socket::UnixStream;

use crate::editing::Editing;
use crate::params::Params;

/// What the plugin and its link share.
pub struct Shared {
    pub editing: Mutex<Option<Editing>>,
    /// Set when the plugin goes, for the link to stop.
    pub stopping: AtomicBool,
    /// Names this instance to the controller.
    pub instance: String,
    /// A patch the host has loaded, with the host's slots saved with it, until activating takes
    /// it up.
    pub loaded: Mutex<Option<(SavedPatch, Vec<crate::params::SavedSlot>)>>,
    /// How the instance is running, for the controller.
    pub running: Running,
    /// What the patch's probes said, from the audio thread, for as long as it is active.
    pub readings: Mutex<Option<rtrb::Consumer<Reading>>>,
    /// Modules the engine found unsound, from the audio thread, to be built anew
    /// ([`Editing::renew`]).
    pub unsound: Mutex<Option<rtrb::Consumer<ModuleId>>>,
    /// What the instance adds to the velocity of every note its host plays, from -127 to 127
    /// (Rory, 3 October 2026, for testing from a keyboard whose velocity cannot be set): set
    /// by the editing side, read by the audio thread at each block, and not saved.
    pub velocity_add: Arc<AtomicI32>,
    /// The limiter and the level tone as the controller set them (crate::safety), read by the
    /// audio thread at each block, and not saved.
    pub safety: Arc<crate::safety::Settings>,
    /// The host's tempo, in beats a minute, as the bits of an f32: set by the audio thread from
    /// the host's transport, and read by an edit that plays the patch.
    pub tempo: Arc<AtomicU32>,
    /// The host, for what may be asked of it from any thread: none in tests.
    pub host: Option<HostSharedHandle<'static>>,
    /// The host's parameters.
    pub params: Arc<Params>,
    /// Values the host set through the audio thread, each a slot and where it is from 0 to 1,
    /// for the link to put into the patch.
    pub from_host: Mutex<Option<rtrb::Consumer<(u32, f32)>>>,
    /// Whether the instance is the effect, which starts from the effect's patch
    /// (`calmsynth_editing::effect_patch`) where the instrument starts from the player's init patch.
    pub effect: bool,
    /// A file's preview, played beside the patch (crate::preview).
    pub preview: Arc<crate::preview::Preview>,
    /// The patch's revision as the host was last told of it ([`Shared::tell_host_of_patch`]);
    /// [`NOT_TOLD`] until the patch is first seen, and again once the host has loaded a state,
    /// which is no change the host does not know of.
    pub told_revision: AtomicU64,
    /// Set where the patch has changed since the host last saved or loaded it, for the main
    /// thread to tell the host its saved state is stale.
    pub state_stale: AtomicBool,
    /// Set where the host says its track has changed, for the main thread to ask its name.
    pub track_changed: AtomicBool,
    /// The name the host's track last gave the instance, which a later one replaces; a name the
    /// player gave is left alone.
    pub track_name: Mutex<Option<String>>,
}

/// No revision the host has been told of.
pub const NOT_TOLD: u64 = u64::MAX;

impl Shared {
    /// Puts what the host set through the audio thread into the patch, and says so if
    /// anything changed.
    pub fn hear_host(&self) {
        let mut from_host = self.from_host.lock().expect("never poisoned");
        let Some(from_host) = from_host.as_mut() else { return };
        if from_host.is_empty() {
            return;
        }
        let mut editing = self.editing.lock().expect("never poisoned");
        let Some(editing) = editing.as_mut() else { return };
        let mut edited = false;
        while let Ok((slot, x)) = from_host.pop() {
            edited |= editing.hear_host(slot as usize, x, true) == crate::editing::Heard::Setting;
        }
        if edited {
            editing.revision += 1;
            self.restart_if_later(editing);
        }
    }

    /// Builds anew the modules the engine has found unsound since this was last called, with
    /// the rings at their ports. Where the editing side is busy they are let go: the engine
    /// tells of a module still unsound once a second.
    pub fn renew_unsound(&self) {
        let mut unsound = self.unsound.lock().expect("never poisoned");
        let Some(unsound) = unsound.as_mut() else { return };
        if unsound.is_empty() {
            return;
        }
        let found: Vec<ModuleId> = std::iter::from_fn(|| unsound.pop().ok()).collect();
        let mut editing = self.editing.lock().expect("never poisoned");
        if let Some(editing) = editing.as_mut() {
            editing.renew(found);
        }
    }

    /// Asks the host's main thread to look at the parameters where their names or values have
    /// changed other than by the host's hand.
    pub fn tell_host_of_params(&self) {
        let params = &self.params;
        if params.info_changed.load(Ordering::Relaxed) || params.values_changed.load(Ordering::Relaxed) {
            if let Some(host) = &self.host {
                host.request_callback();
            }
        }
        // A macro module came or went: the order changes, which only a restart can do.
        if params.restart_wanted.swap(false, Ordering::Relaxed) {
            if let Some(host) = &self.host {
                crate::log("a macro module came or went: asking for a restart to reorder the parameters");
                host.request_restart();
            }
        }
    }

    /// Tells the host, by way of its main thread, that the state it saved is stale, where the
    /// patch has changed since the host was last told (Rory, 9 December 2026: a host that keeps
    /// the patch with a song must know there is something to save). The first sight of the
    /// patch, and one the host has just loaded, are not changes.
    pub fn tell_host_of_patch(&self) {
        let Some(revision) = self.editing.lock().expect("never poisoned").as_ref().map(|editing| editing.revision)
        else {
            return;
        };
        let before = self.told_revision.swap(revision, Ordering::Relaxed);
        if before != revision && before != NOT_TOLD {
            self.state_stale.store(true, Ordering::Relaxed);
            if let Some(host) = &self.host {
                host.request_callback();
            }
        }
    }

    /// Asks the host to deactivate and activate the plugin again where the patch's latency is
    /// no longer what the host was told at activation, as CLAP has a latency change announced
    /// while the plugin is being activated: activating tells it the new one.
    pub fn restart_if_later(&self, editing: &Editing) {
        let told = self.running.setup.lock().expect("never poisoned").latency;
        if editing.latency as u32 != told {
            if let Some(host) = &self.host {
                crate::log(&format!(
                    "the latency is {} samples, the host was told {told}: asking for a restart",
                    editing.latency
                ));
                host.request_restart();
            }
        }
    }

    /// Every macro not at 0, numbered from 1.
    pub fn macros_set(&self) -> Vec<protocol::MacroValue> {
        self.params
            .macros
            .iter()
            .enumerate()
            .map(|(index, bits)| (index, f32::from_bits(bits.load(Ordering::Relaxed))))
            .filter(|&(_, value)| value != 0.0)
            .map(|(index, value)| protocol::MacroValue { number: index as u32 + 1, value })
            .collect()
    }
}

/// How the instance is running: set up by the main thread when the host activates it, counted
/// by the audio thread, and read and started afresh by the link once a second. The audio thread
/// only stores and adds, and never waits.
#[derive(Default)]
pub struct Running {
    pub setup: Mutex<Setup>,
    pub tasks: AtomicU32,
    pub voices: AtomicU32,
    pub sounding: AtomicU32,
    pub memory: AtomicU64,
    /// Since the link last read them: the blocks processed, the sum of their loads, and the
    /// worst, in millionths of the time each block sounded for.
    blocks: AtomicU64,
    load: AtomicU64,
    worst: AtomicU32,
    /// For the worst block: the milliseconds sound had been being made when it began, or
    /// u32::MAX where none was, and how many voices were sounding after it.
    worst_after: AtomicU32,
    worst_sounding: AtomicU32,
    /// How far behind the instance is, in nanoseconds: each block adds the time it took less the
    /// time it sounds for, and it is never below 0. Only the audio thread writes it. And the
    /// most it reached since the link last read.
    debt: AtomicU64,
    worst_debt: AtomicU64,
    /// The loudest sample the host sent on each input port since the link last read, as the
    /// bits of an f32: whether anything is reaching each, for the controller to say.
    input_peaks: [AtomicU32; crate::INPUT_PORTS],
}

/// What the host set the instance up with, when it last activated it.
#[derive(Clone, Default)]
pub struct Setup {
    pub host: String,
    pub sample_rate: f64,
    pub largest_block: u32,
    pub latency: u32,
    pub thread_pool: bool,
}

impl Running {
    /// Counts a block of `frames` samples that took `took` to make. `after` is how long sound
    /// had been being made when it began, in seconds from the first of the voices then
    /// sounding, or nothing where none was; `sounding` is how many were sounding when it ended.
    /// Both are kept for the worst block since the link last read, so that the controller can
    /// say where in a sound a block over its time fell. A block that is `idle`, silent after
    /// seconds of silence, is counted in the mean but never the worst: a host lets the threads
    /// of a silent plugin sleep, and the block that wakes them is slow for the host's reasons
    /// (Rory, 4 October 2026).
    pub fn count_block(
        &self,
        took: Duration,
        frames: usize,
        sample_rate: f64,
        after: Option<f64>,
        sounding: u32,
        idle: bool,
    ) {
        if frames == 0 {
            return;
        }
        let load = took.as_secs_f64() * sample_rate / frames as f64;
        let millionths = (load * 1e6).min(f64::from(u32::MAX)) as u32;
        self.blocks.fetch_add(1, Ordering::Relaxed);
        self.load.fetch_add(u64::from(millionths), Ordering::Relaxed);
        // The debt: a block late by a little is made up by the quick ones after it, as the
        // audio the driver holds ahead covers it, and only lateness that piles up is heard.
        // An idle block pays it down and adds nothing, for the reason it is never the worst.
        let sounds_for = (frames as f64 / sample_rate * 1e9).round() as u64;
        let took = if idle { 0 } else { u64::try_from(took.as_nanos()).unwrap_or(u64::MAX) };
        let debt = self.debt.load(Ordering::Relaxed).saturating_add(took).saturating_sub(sounds_for);
        self.debt.store(debt, Ordering::Relaxed);
        self.worst_debt.fetch_max(debt, Ordering::Relaxed);
        if idle {
            return;
        }
        if self.worst.fetch_max(millionths, Ordering::Relaxed) < millionths {
            let after = after.map_or(u32::MAX, |seconds| (seconds * 1000.0).min(f64::from(u32::MAX - 1)) as u32);
            self.worst_after.store(after, Ordering::Relaxed);
            self.worst_sounding.store(sounding, Ordering::Relaxed);
        }
    }

    /// Counts the loudest sample of each input port over a block, by the audio thread.
    pub fn count_inputs(&self, peaks: [f32; crate::INPUT_PORTS]) {
        for (kept, peak) in self.input_peaks.iter().zip(peaks) {
            // Positive floats order as their bits do.
            kept.fetch_max(peak.to_bits(), Ordering::Relaxed);
        }
    }

    /// What there is to tell, the counts started afresh.
    pub fn info(&self) -> protocol::Info {
        let setup = self.setup.lock().expect("never poisoned").clone();
        let blocks = self.blocks.swap(0, Ordering::Relaxed);
        let load = self.load.swap(0, Ordering::Relaxed);
        let worst = self.worst.swap(0, Ordering::Relaxed);
        let worst_after = self.worst_after.swap(u32::MAX, Ordering::Relaxed);
        let worst_sounding = self.worst_sounding.swap(0, Ordering::Relaxed);
        let worst_debt = self.worst_debt.swap(0, Ordering::Relaxed);
        protocol::Info {
            host: setup.host,
            sample_rate: setup.sample_rate,
            largest_block: setup.largest_block,
            latency: setup.latency,
            thread_pool: setup.thread_pool,
            tasks: self.tasks.load(Ordering::Relaxed),
            voices: self.voices.load(Ordering::Relaxed),
            sounding: self.sounding.load(Ordering::Relaxed),
            memory: self.memory.load(Ordering::Relaxed),
            blocks,
            load: if blocks == 0 { 0.0 } else { (load as f64 / blocks as f64 / 1e6) as f32 },
            worst_load: worst as f32 / 1e6,
            macros: Vec::new(),
            worst_after: (worst > 0 && worst_after != u32::MAX).then(|| worst_after as f32 / 1000.0),
            worst_sounding,
            worst_debt: worst_debt as f32 / 1e9,
            inputs: self.input_peaks.iter().map(|peak| f32::from_bits(peak.swap(0, Ordering::Relaxed))).collect(),
        }
    }
}

/// How often the link tells the controller how the instance is running.
const INFO_EVERY: Duration = Duration::from_secs(1);

impl Shared {
    /// The patch as the host saves it: one loaded and not yet taken up, or the one playing, or
    /// before anything has been built, the one the plugin starts with.
    pub fn saved(&self) -> SavedPatch {
        if let Some((loaded, _)) = self.loaded.lock().expect("never poisoned").as_ref() {
            return loaded.clone();
        }
        match self.editing.lock().expect("never poisoned").as_ref() {
            Some(editing) => editing.saved(),
            None => {
                let (document, about, _) = crate::patch::starting(self.effect);
                calmsynth_patchfile::save(&document, None).with_about(&about)
            }
        }
    }
}

/// How long the link waits on the socket before looking at whether it should stop, and at what
/// the audio thread has handed back.
const LOOK: Duration = Duration::from_millis(100);

/// Runs until the plugin stops it, connecting to the controller's socket at `path`.
pub fn run(shared: Arc<Shared>, path: std::path::PathBuf) {
    while !shared.stopping.load(Ordering::Relaxed) {
        drop_returned(&shared);
        if let Ok(stream) = UnixStream::connect(&path) {
            crate::log("connected to the controller");
            converse(&shared, stream);
            // A preview is the controller's: with it gone, nothing is left sounding.
            shared.preview.stop();
            crate::log("the controller's connection ended");
        }
        // Not listening, or the connection ended: look again in a second, a little at a time. A
        // controller that refuses the plugin at once, as one of another protocol does, is then
        // tried once a second and not as fast as the socket allows.
        for _ in 0..10 {
            if shared.stopping.load(Ordering::Relaxed) {
                return;
            }
            std::thread::sleep(LOOK);
            drop_returned(&shared);
            readings_waiting(&shared);
            // What the host sets goes into the patch whether or not a controller listens; the
            // rests it moved are kept for one, and the host is told of the parameters.
            shared.hear_host();
            shared.renew_unsound();
            shared.renew_unsound();
            shared.tell_host_of_params();
            shared.tell_host_of_patch();
        }
    }
}

/// The readings waiting, as the protocol has them; none are kept while no controller listens.
fn readings_waiting(shared: &Shared) -> Vec<FromPlugin> {
    let mut readings = shared.readings.lock().expect("never poisoned");
    let Some(readings) = readings.as_mut() else {
        return Vec::new();
    };
    std::iter::from_fn(|| readings.pop().ok())
        .map(|reading| {
            let report = reading.report;
            let told = |values: [f32; 2]| {
                values[..report.values].iter().map(|&value| value.is_finite().then_some(value)).collect()
            };
            FromPlugin::Reading(protocol::Reading {
                module: reading.module.number(),
                voice: report.voice.map(|voice| voice as u32),
                time: reading.time,
                reads: report.reads.into(),
                left: told(report.left),
                right: told(report.right),
            })
        })
        .collect()
}

fn drop_returned(shared: &Shared) {
    if let Some(editing) = shared.editing.lock().expect("never poisoned").as_mut() {
        editing.drop_returned();
    }
}

fn not_running(id: u64) -> protocol::Reply {
    protocol::Reply {
        id,
        revision: 0,
        error: Some("the synthesizer is not running yet".into()),
        made: None,
        table: None,
        said: Vec::new(),
        read: None,
    }
}

/// A table edit that takes long, one that plays the patch or reads a file: the table is made
/// from a copy of the patch with the lock let go, so that the host's main thread never waits
/// on it, and given to the module once made. An edit made meanwhile stands; only the table is
/// put in.
fn slowly(shared: &Shared, id: u64, module: u32, edit: &protocol::TableEdit) -> protocol::Reply {
    let macros = shared.macros_set().into_iter().map(|set| (set.number as usize, set.value)).collect();
    let copied = shared
        .editing
        .lock()
        .expect("never poisoned")
        .as_ref()
        .map(|editing| (editing.document.clone(), editing.surroundings(macros)));
    let Some((document, surroundings)) = copied else {
        return not_running(id);
    };
    let module = calmsynth_engine::ModuleId::from_number(module);
    let made = calmsynth_editing::made_table(&document, module, edit, &surroundings);
    let mut editing = shared.editing.lock().expect("never poisoned");
    match editing.as_mut() {
        Some(editing) => {
            let reply = editing.install_table(id, module, made, false);
            shared.restart_if_later(editing);
            reply
        }
        None => not_running(id),
    }
}

/// The reply to a request that changes nothing in the patch and has nothing to say.
fn unchanged(shared: &Shared, id: u64) -> protocol::Reply {
    match shared.editing.lock().expect("never poisoned").as_ref() {
        Some(editing) => protocol::Reply {
            id,
            revision: editing.revision,
            error: None,
            made: None,
            table: None,
            said: Vec::new(),
            read: None,
        },
        None => not_running(id),
    }
}

/// A rendering takes as long as the patch takes to play: it is played from a copy of the patch
/// with the lock let go, as a slow table edit is, with the macros where the host has them.
/// Nothing is put back; the patch may have changed meanwhile, and the file is of the patch as
/// it was when asked.
fn rendered(shared: &Shared, id: u64, key: u8, seconds: f64, velocity: f32, path: &str) -> protocol::Reply {
    let macros = shared.macros_set().into_iter().map(|set| (set.number as usize, set.value)).collect();
    let copied = shared
        .editing
        .lock()
        .expect("never poisoned")
        .as_ref()
        .map(|editing| (editing.document.clone(), editing.surroundings(macros)));
    let Some((document, surroundings)) = copied else {
        return not_running(id);
    };
    let error = crate::editing::render(&document, &surroundings, key, seconds, velocity, path).err();
    let editing = shared.editing.lock().expect("never poisoned");
    match editing.as_ref() {
        Some(editing) => protocol::Reply {
            id,
            revision: editing.revision,
            error,
            made: None,
            table: None,
            said: Vec::new(),
            read: None,
        },
        None => not_running(id),
    }
}

/// A roll is heard before it is kept, a note played for each roll drawn: it is rolled on a copy
/// of the patch with the lock let go, as a rendering is, with the macros where the host has
/// them, and what it moved is then put on the patch as it stands, edits made meanwhile kept.
fn randomized(shared: &Shared, id: u64, command: &protocol::Command) -> protocol::Reply {
    let macros = shared.macros_set().into_iter().map(|set| (set.number as usize, set.value)).collect();
    let copied = shared
        .editing
        .lock()
        .expect("never poisoned")
        .as_ref()
        .map(|editing| (editing.document.clone(), editing.surroundings(macros)));
    let Some((document, surroundings)) = copied else {
        return not_running(id);
    };
    let rolled =
        calmsynth_editing::randomize::requested(&document, command, &surroundings).expect("a roll is asked for");
    let mut editing = shared.editing.lock().expect("never poisoned");
    match editing.as_mut() {
        Some(editing) => {
            let reply = editing.install_roll(id, rolled);
            shared.restart_if_later(editing);
            reply
        }
        None => not_running(id),
    }
}

/// Talks to one connected controller until it goes or the plugin stops.
fn converse(shared: &Shared, mut stream: UnixStream) {
    if stream.set_read_timeout(Some(LOOK)).is_err() {
        return;
    }
    let hello = FromPlugin::Hello(protocol::Hello {
        protocol: protocol::PROTOCOL,
        synth: "CalmSynth".into(),
        version: env!("CARGO_PKG_VERSION").into(),
        instance: shared.instance.clone(),
        name: shared.editing.lock().expect("never poisoned").as_ref().and_then(|editing| editing.name.clone()),
        catalogue: calmsynth_editing::hello_catalogue().0.clone(),
        tags: calmsynth_editing::hello_catalogue().1.clone(),
    });
    if stream.write_all(&protocol::frame(&hello)).is_err() {
        return;
    }
    let mut sent_revision = None;
    // Each macro as the controller was last told of it; at 0 to begin with, so that every macro
    // not at 0 is told of once the patch has gone.
    let mut told_macros = vec![0.0f32; calmsynth_engine::MACROS];
    let mut informed = Instant::now();
    let mut frames = Frames::new();
    let mut buffer = vec![0u8; 64 * 1024];
    while !shared.stopping.load(Ordering::Relaxed) {
        shared.hear_host();
        shared.tell_host_of_params();
        shared.tell_host_of_patch();
        // The patch whenever it has changed, by a request or otherwise.
        let outgoing = {
            let mut editing = shared.editing.lock().expect("never poisoned");
            let Some(editing) = editing.as_mut() else {
                std::thread::sleep(LOOK);
                continue;
            };
            editing.drop_returned();
            (sent_revision != Some(editing.revision)).then(|| {
                sent_revision = Some(editing.revision);
                FromPlugin::Patch(editing.patch())
            })
        };
        if let Some(patch) = outgoing {
            if stream.write_all(&protocol::frame(&patch)).is_err() {
                return;
            }
        }
        // Rests the host moved: the patch is as it was but for them, so they go alone.
        let moved = shared
            .editing
            .lock()
            .expect("never poisoned")
            .as_mut()
            .map(|editing| editing.take_moved())
            .unwrap_or_default();
        if !moved.is_empty() {
            let rests = FromPlugin::Rests(protocol::Rests { rests: moved });
            if stream.write_all(&protocol::frame(&rests)).is_err() {
                return;
            }
        }
        // Macros moved by the host or the controller since the controller was last told.
        let macros: Vec<protocol::MacroValue> = told_macros
            .iter_mut()
            .enumerate()
            .filter_map(|(index, told)| {
                let value = shared.params.macro_value(index);
                (value.to_bits() != told.to_bits()).then(|| {
                    *told = value;
                    protocol::MacroValue { number: index as u32 + 1, value }
                })
            })
            .collect();
        if !macros.is_empty() {
            let message = FromPlugin::Macros(protocol::Macros { macros });
            if stream.write_all(&protocol::frame(&message)).is_err() {
                return;
            }
        }
        for reading in readings_waiting(shared) {
            if stream.write_all(&protocol::frame(&reading)).is_err() {
                return;
            }
        }
        if informed.elapsed() >= INFO_EVERY {
            informed = Instant::now();
            let info = FromPlugin::Info(protocol::Info { macros: shared.macros_set(), ..shared.running.info() });
            if stream.write_all(&protocol::frame(&info)).is_err() {
                return;
            }
        }
        match stream.read(&mut buffer) {
            Ok(0) => return,
            Ok(read) => frames.push(&buffer[..read]),
            Err(error) if matches!(error.kind(), ErrorKind::WouldBlock | ErrorKind::TimedOut) => {}
            Err(_) => return,
        }
        while let Some(message) = frames.next::<FromController>() {
            let Ok(FromController::Request(request)) = message else {
                crate::log("the controller sent what is not a message");
                return;
            };
            let reply = match &request.command {
                protocol::Command::EditTable { module, edit } if calmsynth_editing::is_slow(edit) => {
                    slowly(shared, request.id, *module, edit)
                }
                protocol::Command::Render { key, seconds, velocity, path } => {
                    rendered(shared, request.id, *key, *seconds, *velocity, path)
                }
                // A preview is made and heard away from the patch and from this thread.
                protocol::Command::Preview { path, voice, key, gain } => {
                    let tempo = f32::from_bits(shared.tempo.load(Ordering::Relaxed));
                    shared.preview.ask(path, *voice, *key, *gain, tempo);
                    unchanged(shared, request.id)
                }
                protocol::Command::SetPreviewGain { gain } => {
                    shared.preview.set_gain(*gain);
                    unchanged(shared, request.id)
                }
                protocol::Command::StopPreview => {
                    shared.preview.stop();
                    unchanged(shared, request.id)
                }
                command @ (protocol::Command::Randomize { .. } | protocol::Command::RandomizePatch { .. }) => {
                    randomized(shared, request.id, command)
                }
                _ => {
                    let mut editing = shared.editing.lock().expect("never poisoned");
                    match editing.as_mut() {
                        Some(editing) => {
                            let reply = editing.apply(request);
                            shared.restart_if_later(editing);
                            reply
                        }
                        None => not_running(request.id),
                    }
                }
            };
            if stream.write_all(&protocol::frame(&FromPlugin::Reply(reply))).is_err() {
                return;
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use std::io::{Read, Write};

    use calmsynth_engine::{EngineConfig, Planner};
    use calmsynth_protocol::{Command, Request};
    use calmsynth_protocol::socket::UnixListener;

    use super::*;

    /// Reads messages from the plugin until one comes that `wanted` accepts.
    fn until(stream: &mut UnixStream, frames: &mut Frames, wanted: impl Fn(&FromPlugin) -> bool) -> FromPlugin {
        let mut buffer = [0u8; 4096];
        loop {
            while let Some(message) = frames.next::<FromPlugin>() {
                let message = message.unwrap();
                if wanted(&message) {
                    return message;
                }
            }
            let read = stream.read(&mut buffer).unwrap();
            assert!(read > 0, "the plugin went");
            frames.push(&buffer[..read]);
        }
    }

    #[test]
    fn a_controller_hears_the_patch_and_changes_it() {
        let path = std::env::temp_dir().join(format!("calmsynth-test-{}.sock", std::process::id()));
        let _ = std::fs::remove_file(&path);
        let listener = UnixListener::bind(&path).unwrap();

        let config = EngineConfig::at(48_000.0);
        let (to_audio, mut plans) = rtrb::RingBuffer::new(8);
        let (_finished, returned) = rtrb::RingBuffer::new(8);
        let velocity_add = Arc::new(AtomicI32::new(0));
        let tempo = Arc::new(AtomicU32::new(120.0f32.to_bits()));
        let shared = Arc::new(Shared {
            editing: Mutex::new(Some(Editing {
                document: calmsynth_editing::default_patch(),
                planner: Planner::new(config),
                revision: 0,
                saved_revision: 0,
                init_path: None,
                name: None,
                about: Default::default(),
                velocity_add: Arc::clone(&velocity_add),
                safety: Default::default(),
                tempo: Arc::clone(&tempo),
                to_audio,
                returned,
                to_play: rtrb::RingBuffer::new(4).0,
                latency: 0,
                params: Arc::new(Params::default()),
                moved: Vec::new(),
                tables_before: Default::default(),
                last_roll: Vec::new(),
                code_folder: None,
            })),
            stopping: AtomicBool::new(false),
            instance: "test".into(),
            loaded: Mutex::new(None),
            running: Running::default(),
            readings: Mutex::new(None),
            unsound: Mutex::new(None),
            velocity_add,
            safety: Default::default(),
            tempo: Arc::clone(&tempo),
            host: None,
            params: Arc::new(Params::default()),
            from_host: Mutex::new(None),
            effect: false,
            preview: Default::default(),
            told_revision: AtomicU64::new(NOT_TOLD),
            state_stale: AtomicBool::new(false),
            track_changed: AtomicBool::new(false),
            track_name: Mutex::new(None),
        });
        shared.running.setup.lock().unwrap().host = "the test".into();
        let (mut probed, to_send) = rtrb::RingBuffer::new(8);
        *shared.readings.lock().unwrap() = Some(to_send);
        shared.running.count_block(Duration::from_millis(1), 48, 48_000.0, Some(0.25), 3, false);
        shared.running.count_block(Duration::from_micros(250), 48, 48_000.0, None, 0, false);
        let link = {
            let (shared, path) = (Arc::clone(&shared), path.clone());
            std::thread::spawn(move || run(shared, path))
        };

        let (mut stream, _) = listener.accept().unwrap();
        stream.set_read_timeout(Some(Duration::from_secs(5))).unwrap();
        let mut frames = Frames::new();
        let hello = until(&mut stream, &mut frames, |_| true);
        assert!(
            matches!(&hello, FromPlugin::Hello(hello) if hello.instance == "test" && hello.protocol == protocol::PROTOCOL)
        );
        let first = until(&mut stream, &mut frames, |m| matches!(m, FromPlugin::Patch(_)));
        let FromPlugin::Patch(first) = first else { unreachable!() };
        // How many voices, as the patch's note says (docs/ideas.md, section 2.6).
        let polyphony = |patch: &protocol::Patch| {
            let note = patch.modules.iter().find(|m| m.kind == "note").expect("a note");
            let setting = note.settings.iter().find(|s| s.name == "polyphony").expect("its polyphony");
            match &setting.value {
                protocol::SettingValue::Choice { chosen, options } => options[*chosen as usize].clone(),
                other => panic!("{other:?}"),
            }
        };
        assert_eq!((first.revision, polyphony(&first.patch).as_str()), (0, "16 voices"));
        // The patch as it first is is no change for the host to save.
        assert!(!shared.state_stale.load(Ordering::Relaxed));
        let note = first.patch.modules.iter().find(|m| m.kind == "note").unwrap().id;

        let ask = |stream: &mut UnixStream, id, command| {
            let request = FromController::Request(Request { id, command });
            stream.write_all(&protocol::frame(&request)).unwrap();
        };
        // Choice 9 of mono with glide, mono retriggering, 1 voice, and on: 8 voices.
        ask(
            &mut stream,
            1,
            Command::SetSetting {
                module: note,
                setting: "polyphony".into(),
                value: protocol::SettingChange::Choice { chosen: 9 },
            },
        );
        let reply = until(&mut stream, &mut frames, |m| matches!(m, FromPlugin::Reply(_)));
        assert_eq!(
            reply,
            FromPlugin::Reply(protocol::Reply {
                id: 1,
                revision: 1,
                error: None,
                made: None,
                table: None,
                said: Vec::new(),
                read: None,
            })
        );
        let changed = until(&mut stream, &mut frames, |m| matches!(m, FromPlugin::Patch(_)));
        let FromPlugin::Patch(changed) = changed else { unreachable!() };
        assert_eq!((changed.revision, polyphony(&changed.patch).as_str()), (1, "8 voices"));
        // And the host's saved state is stale, for its main thread to be told.
        assert!(shared.state_stale.load(Ordering::Relaxed));
        assert!(matches!(plans.pop(), Ok(crate::editing::ToAudio::Plan(_))), "a new plan went to the audio thread");

        ask(&mut stream, 2, Command::RemoveModule { module: 999 });
        let refused = until(&mut stream, &mut frames, |m| matches!(m, FromPlugin::Reply(_)));
        assert_eq!(
            refused,
            FromPlugin::Reply(protocol::Reply {
                id: 2,
                revision: 1,
                error: Some("there is no such module".into()),
                made: None,
                table: None,
                said: Vec::new(),
                read: None,
            })
        );
        assert!(plans.pop().is_err(), "a refusal builds no plan");

        // Within a second, how it is running: two blocks, of loads 1 and a quarter.
        let info = until(&mut stream, &mut frames, |m| matches!(m, FromPlugin::Info(_)));
        let FromPlugin::Info(info) = info else { unreachable!() };
        assert_eq!((info.host.as_str(), info.blocks), ("the test", 2));
        assert!((info.load - 0.625).abs() < 1e-4 && (info.worst_load - 1.0).abs() < 1e-4);
        // The worst of them began a quarter of a second into the sound, with three voices.
        assert_eq!((info.worst_after, info.worst_sounding), (Some(0.25), 3));

        // A probe's reading, as the audio thread hands it over: a range, one side not finite.
        probed
            .push(Reading {
                module: calmsynth_engine::ModuleId::from_number(4),
                time: 480,
                report: calmsynth_engine::Report {
                    voice: Some(1),
                    at: 0,
                    latest_only: true,
                    always: false,
                    reads: "range",
                    values: 2,
                    left: [-1.0, 0.5],
                    right: [f32::NAN, f32::INFINITY],
                },
            })
            .unwrap();
        let reading = until(&mut stream, &mut frames, |m| matches!(m, FromPlugin::Reading(_)));
        assert_eq!(
            reading,
            FromPlugin::Reading(protocol::Reading {
                module: 4,
                voice: Some(1),
                time: 480,
                reads: "range".into(),
                left: vec![Some(-1.0), Some(0.5)],
                right: vec![None, None],
            })
        );

        shared.stopping.store(true, Ordering::Relaxed);
        link.join().unwrap();
        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn an_idle_block_is_in_the_mean_and_never_the_worst() {
        let running = Running::default();
        // Ten times its time, silent after silence; and one block of all of it, sounding.
        running.count_block(Duration::from_millis(10), 48, 48_000.0, None, 0, true);
        running.count_block(Duration::from_millis(1), 48, 48_000.0, Some(0.5), 2, false);
        let info = running.info();
        assert_eq!(info.blocks, 2);
        assert!((info.load - 5.5).abs() < 1e-4, "{}", info.load);
        assert!((info.worst_load - 1.0).abs() < 1e-4, "{}", info.worst_load);
        assert_eq!((info.worst_after, info.worst_sounding), (Some(0.5), 2));
    }

    #[test]
    fn lateness_is_a_debt_the_quick_blocks_pay_off() {
        let running = Running::default();
        // Blocks of a millisecond: one taking 1.5 ms, then quarters, pay off its half.
        running.count_block(Duration::from_micros(1500), 48, 48_000.0, None, 1, false);
        running.count_block(Duration::from_micros(250), 48, 48_000.0, None, 1, false);
        let info = running.info();
        assert!((info.worst_debt - 0.0005).abs() < 1e-6, "{}", info.worst_debt);
        // The next second starts from what is still owed, nothing, so its worst is 0.
        running.count_block(Duration::from_micros(250), 48, 48_000.0, None, 1, false);
        assert_eq!(running.info().worst_debt, 0.0);
        // Twenty blocks each a tenth over pile up to 2 ms; an idle block pays a millisecond off.
        for _ in 0..20 {
            running.count_block(Duration::from_micros(1100), 48, 48_000.0, None, 1, false);
        }
        running.count_block(Duration::from_millis(10), 48, 48_000.0, None, 0, true);
        running.count_block(Duration::from_millis(1), 48, 48_000.0, None, 1, false);
        let info = running.info();
        assert!((info.worst_debt - 0.002).abs() < 1e-6, "{}", info.worst_debt);
        assert_eq!(running.debt.load(Ordering::Relaxed), 1_000_000);
    }
}
