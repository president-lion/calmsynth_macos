//! The plugin: the engine, as a CLAP instrument a host loads, by way of clack; and the same as
//! an effect, a second plugin in the same file (`Factory`), which starts from the host's input
//! straight through.
//!
//! It starts from one patch, made here, with every one of its macros shown to the host as a
//! parameter, and a controller connected over its socket may change it. The host saves the patch
//! with its project, with the macros' values, as NIH-plug saved them before
//! (docs/plugin/clap.md, section 11), so that a project saved by either loads in the other.
//!
//! Three kinds of thread touch it. The host's main thread activates it and saves and loads its
//! state; the audio thread processes, and asks the host's thread pool, where it has one, to run
//! the shards of the voices side by side on the host's own threads; and the link, a thread of the
//! plugin's own, talks to the controller. The patch and its planner, the editing side, are behind
//! a lock that the main thread and the link take and the audio thread never does; new plans reach
//! the audio thread through a lock-free queue, and old ones go back through another to be dropped
//! off it.

use std::cell::RefCell;
use std::collections::HashMap;
use std::ffi::CStr;
use std::fmt::Write as _;
use std::io::{Read, Write as _};
use std::sync::atomic::{AtomicBool, AtomicI32, AtomicPtr, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Mutex};

use calmsynth_engine::{
    Engine, EngineConfig, Event, Handover, MACROS, Parallel, Planner, Played, Reading, Serial, Shard,
};
use calmsynth_patchfile::SavedPatch;
use clack_extensions::audio_ports::{
    AudioPortFlags, AudioPortInfo, AudioPortInfoWriter, AudioPortType, PluginAudioPorts, PluginAudioPortsImpl,
};
use clack_extensions::latency::{HostLatency, PluginLatency, PluginLatencyImpl};
use clack_extensions::note_ports::{
    NoteDialect, NoteDialects, NotePortInfo, NotePortInfoWriter, PluginNotePorts, PluginNotePortsImpl,
};
use clack_extensions::params::{
    HostParams, ParamDisplayWriter, ParamInfo, ParamInfoFlags, ParamInfoWriter, ParamRescanFlags,
    PluginAudioProcessorParams, PluginMainThreadParams, PluginParams,
};
use clack_extensions::state::{HostState, PluginState, PluginStateImpl};
use clack_extensions::track_info::{HostTrackInfo, PluginTrackInfo, PluginTrackInfoImpl, TrackInfoBuffer};
use clack_extensions::thread_pool::{HostThreadPool, PluginThreadPool, PluginThreadPoolImpl};
use clack_plugin::entry::prelude::{
    EntryFactories, EntryLoadError, HostInfo, PluginFactoryImpl, PluginFactoryWrapper, PluginInstance,
};
use clack_plugin::events::event_types::{NoteExpressionType, ParamValueEvent, TransportEvent, TransportFlags};
use clack_plugin::events::spaces::CoreEventSpace;
use clack_plugin::events::{Match, Pckn};
use clack_plugin::prelude::*;
use clack_plugin::stream::{InputStream, OutputStream};
use clack_plugin::utils::Cookie;

mod editing;
mod link;
mod params;
mod patch;
mod playing;
mod preview;
mod safety;

use editing::{Editing, ToAudio};
use link::{Running, Setup, Shared};
use params::{Entry, POOL, Params, SavedSlot, slot_id, slot_of_id};

/// Under this, about -120 dB, a block's output is silence.
const QUIET: f32 = 1e-6;
/// How long the output must have been silent before a slow, silent block is not counted as the
/// worst.
const IDLE_AFTER_SECONDS: f64 = 2.0;

/// How many values set by the host may wait for the link to put them into the patch; more are
/// dropped, and the lane sends them again as it moves.
const FROM_HOST_WAITING: usize = 1024;

/// How many plans may wait to come back from the audio thread.
const PLANS_IN_FLIGHT: usize = 64;

/// How many plans and rests set may wait to reach the audio thread: a held nudge sends a rest
/// many times a second.
const TO_AUDIO_WAITING: usize = 256;

/// How many events a block can carry; any beyond are dropped.
const MOST_EVENTS: usize = 1024;

/// The engine's input ports, each stereo: the main input, three sidechains, and the track's
/// channels 1 and 2 (Rory, 6 and 7 November 2026), their channels in order the engine's
/// (`calmsynth_engine::HOST_INPUT_CHANNELS`).
pub const INPUT_PORTS: usize = calmsynth_engine::HOST_INPUT_CHANNELS / 2;

/// An input port as the host is shown it: its ID, its name, and which of the engine's it is.
struct InputPort {
    id: u32,
    name: &'static [u8],
    engine: usize,
}

/// The instrument's input ports, in the order the host is shown them, which is the order REAPER's
/// pins lay them over a track's channels. REAPER plays what is on a track's channels through an
/// instrument as well as into it, and no pin keeps it out (Rory, 7 November 2026: "an actual
/// REAPER limitation"); so channels 1 and 2 come first, where the instrument's output replaces
/// them, and the main input is on channels 3 and 4 and the sidechains on 5 to 10, which a stereo
/// track does not send on. The IDs are those they had before channels 1 and 2 came.
const INSTRUMENT_INPUTS: [InputPort; 5] = [
    InputPort { id: 5, name: b"Channels 1 and 2", engine: 4 },
    InputPort { id: 1, name: b"Input", engine: 0 },
    InputPort { id: 2, name: b"Sidechain 1", engine: 1 },
    InputPort { id: 3, name: b"Sidechain 2", engine: 2 },
    InputPort { id: 4, name: b"Sidechain 3", engine: 3 },
];

/// The effect's: its main input on channels 1 and 2, which its output replaces, and is heard on
/// the engine's channels 1 and 2 too.
const EFFECT_INPUTS: [InputPort; 4] = [
    InputPort { id: 1, name: b"Input", engine: 0 },
    InputPort { id: 2, name: b"Sidechain 1", engine: 1 },
    InputPort { id: 3, name: b"Sidechain 2", engine: 2 },
    InputPort { id: 4, name: b"Sidechain 3", engine: 3 },
];

/// The engine's port that is the track's channels 1 and 2.
const CHANNELS_1_AND_2: usize = 4;

/// The input ports the host is shown, the instrument's or the effect's.
fn input_ports(effect: bool) -> &'static [InputPort] {
    if effect { &EFFECT_INPUTS } else { &INSTRUMENT_INPUTS }
}

/// How many readings may wait for the link to send them; more are dropped.
const READINGS_WAITING: usize = 1024;
/// How many modules found unsound wait for the link to build them anew.
const UNSOUND_WAITING: usize = 64;

/// How many tasks the voices are split among, where the host has a thread pool: one, every voice
/// on the audio thread, unless CALMSYNTH_THREADS is set to a whole number, at most 64. Split,
/// every side-by-side phase of every chunk waits for the host's slowest thread, and a thread the
/// system puts aside for a while holds up the block: on the RMPx flow, eight tasks halved the
/// median and put one block in a hundred at twenty times its time (docs/engine/performance.md,
/// section 5).
fn tasks_wanted() -> usize {
    std::env::var("CALMSYNTH_THREADS")
        .ok()
        .and_then(|threads| threads.trim().parse::<usize>().ok())
        .unwrap_or(1)
        .clamp(1, 64)
}

/// The ID of the parameter for macro `index`, from 0: NIH-plug's hash of "macro1" onwards, the
/// IDs this plugin gave its macros under NIH-plug, so that automation drawn then stays on them.
fn macro_id(index: usize) -> u32 {
    let mut hash: u32 = 0;
    for byte in format!("macro{}", index + 1).bytes() {
        hash = hash.wrapping_mul(31).wrapping_add(u32::from(byte));
    }
    hash & !(1 << 31)
}

/// The tempo a host's transport says, in beats a minute, where it says one.
fn tempo_of(transport: &TransportEvent) -> Option<f32> {
    (transport.flags.contains(TransportFlags::HAS_TEMPO) && transport.tempo > 0.0).then_some(transport.tempo as f32)
}

/// Where the host's song is, where it says so in beats: its beat, the beat its bar began on, how
/// many beats a bar is by its time signature (four without one), and whether it plays.
fn position_of(transport: &TransportEvent) -> Option<Played> {
    transport.flags.contains(TransportFlags::HAS_BEATS_TIMELINE).then(|| {
        let bar_length = if transport.flags.contains(TransportFlags::HAS_TIME_SIGNATURE)
            && transport.time_signature_denominator > 0
        {
            f64::from(transport.time_signature_numerator) * 4.0 / f64::from(transport.time_signature_denominator)
        } else {
            4.0
        };
        Played::Position {
            beats: transport.song_pos_beats.to_float(),
            bar_start: transport.bar_start.to_float(),
            bar_length,
            playing: transport.flags.contains(TransportFlags::IS_PLAYING),
        }
    })
}

/// A host's velocity, from 0 to 1, with what the instance adds to every one, from -127 to 127
/// as MIDI counts velocity, kept within 0 and 1: a note pressed stays pressed, at 0 if the add
/// takes it there, so that the whole range is reachable from any key.
fn with_velocity_added(velocity: f32, add: i32) -> f32 {
    (velocity + add as f32 / 127.0).clamp(0.0, 1.0)
}

/// What a request to the host's thread pool is to do: the shards, and the work.
struct Job {
    shards: *mut Shard,
    count: usize,
    work: *const (dyn Fn(&mut Shard) + Sync),
}

/// What every thread of the plugin shares: the link's side, the macros' values, and the job the
/// host's threads are running, if any.
pub struct Instance {
    link: Arc<Shared>,
    /// The macro each parameter ID sets.
    macro_of: HashMap<u32, usize>,
    /// The present job, set only while the audio thread waits on the host's thread pool.
    job: AtomicPtr<Job>,
    thread_pool: Option<HostThreadPool>,
    /// The host's side of the latency extension, where it has one.
    host_latency: Option<HostLatency>,
    /// The host's side of the state extension, by which it is told its saved state is stale.
    host_state: Option<HostState>,
    /// The host's side of the track info extension, by which it says what its track is called.
    host_track_info: Option<HostTrackInfo>,
    /// The host's name and version, as it gives them.
    host: String,
}

impl Instance {
    fn macro_value(&self, index: usize) -> f32 {
        self.link.params.macro_value(index)
    }

    fn set_macro(&self, index: usize, value: f32) {
        self.link.params.set_macro(index, value);
    }

    /// Takes up a parameter's new value, and says which macro it was for.
    fn hear_param(&self, id: u32, value: f64) -> Option<usize> {
        let index = *self.macro_of.get(&id)?;
        self.set_macro(index, value as f32);
        Some(index)
    }
}

impl PluginShared<'_> for Instance {}

impl PluginThreadPoolImpl for Instance {
    fn exec(&self, task_index: u32) {
        let job = self.job.load(Ordering::Acquire);
        if job.is_null() {
            return;
        }
        // SAFETY: the job is set only while the audio thread waits in request_exec, which the
        // host returns from once every task has run, and it runs each task once; so the job and
        // the shards outlive this call, and no shard is worked by two threads.
        let job = unsafe { &*job };
        let index = task_index as usize;
        // Flushed here too, and put back after: a host's pool threads may or may not flush, and
        // a part of modes dying away has its top modes too small to be normal for seconds while
        // its low ones ring, which without this is a block in a hundred at ten times its cost
        // (docs/engine/performance.md, section 7).
        let _flushed = FlushDenormals::new();
        if index < job.count {
            unsafe { (*job.work)(&mut *job.shards.add(index)) };
        }
    }
}

/// The host's thread pool, as the engine asks for work to be run side by side.
struct HostPool<'h, 'a> {
    host: RefCell<&'h mut HostAudioProcessorHandle<'a>>,
    pool: HostThreadPool,
    instance: &'a Instance,
}

impl Parallel for HostPool<'_, '_> {
    fn each(&self, shards: &mut [Shard], work: &(dyn Fn(&mut Shard) + Sync)) {
        // SAFETY: the lifetime is only erased for the job's pointer, which is withdrawn before
        // this returns.
        let work: &'static (dyn Fn(&mut Shard) + Sync) = unsafe { std::mem::transmute(work) };
        let mut job = Job { shards: shards.as_mut_ptr(), count: shards.len(), work };
        self.instance.job.store(&mut job, Ordering::Release);
        let ran = self.pool.request_exec(&mut self.host.borrow_mut(), job.count as u32);
        self.instance.job.store(std::ptr::null_mut(), Ordering::Release);
        if ran.is_err() {
            // The host would not; the shards are run here, one after another.
            Serial.each(shards, &|shard| work(shard));
        }
    }
}

pub struct CalmSynth;

impl Plugin for CalmSynth {
    type AudioProcessor<'a> = Processor<'a>;
    type Shared<'a> = Instance;
    type MainThread<'a> = MainThread<'a>;

    fn declare_extensions(builder: &mut PluginExtensions<Self>, _shared: Option<&Instance>) {
        builder
            .register::<PluginAudioPorts>()
            .register::<PluginNotePorts>()
            .register::<PluginParams>()
            .register::<PluginState>()
            .register::<PluginLatency>()
            .register::<PluginTrackInfo>()
            .register::<PluginThreadPool>();
    }
}

/// The instrument's ID, which hosts have saved projects under: never changed.
const INSTRUMENT_ID: &str = "com.calmcomputers.calmsynth";
/// The effect's: the same plugin, starting from the host's input straight through, listed by
/// hosts among effects.
const EFFECT_ID: &str = "com.calmcomputers.calmsynth.effect";

/// What the plugin file gives a host: two plugins, the instrument and the effect, one code
/// (Rory, 6 November 2026). They differ in their descriptors and the patch a new one starts with,
/// and each has its own ID, so a host keeps an instance's state under the one it was made as; a
/// patch file loads into either.
pub struct Factory {
    instrument: PluginDescriptor,
    effect: PluginDescriptor,
}

impl Factory {
    fn new() -> Self {
        use clack_plugin::plugin::features::{AUDIO_EFFECT, INSTRUMENT, STEREO, SYNTHESIZER};
        let described = |id, name, description| {
            PluginDescriptor::new(id, name)
                .with_vendor("CalmComputers")
                .with_url("https://rmichie.com")
                .with_version(env!("CARGO_PKG_VERSION"))
                .with_description(description)
        };
        Self {
            instrument: described(INSTRUMENT_ID, "CalmSynth", "A screen-reader-first modular synthesizer")
                .with_features([INSTRUMENT, SYNTHESIZER, STEREO]),
            effect: described(
                EFFECT_ID,
                "CalmSynth Effect",
                "A screen-reader-first modular synthesizer, as an effect on what the host sends in",
            )
            .with_features([AUDIO_EFFECT, STEREO]),
        }
    }
}

impl PluginFactoryImpl for Factory {
    fn plugin_count(&self) -> u32 {
        2
    }

    fn plugin_descriptor(&self, index: u32) -> Option<&PluginDescriptor> {
        match index {
            0 => Some(&self.instrument),
            1 => Some(&self.effect),
            _ => None,
        }
    }

    fn create_plugin<'a>(&'a self, host_info: HostInfo<'a>, plugin_id: &CStr) -> Option<PluginInstance<'a>> {
        let (descriptor, effect) = if plugin_id == self.instrument.id().unwrap_or_default() {
            (&self.instrument, false)
        } else if plugin_id == self.effect.id().unwrap_or_default() {
            (&self.effect, true)
        } else {
            return None;
        };
        Some(PluginInstance::new::<CalmSynth>(
            host_info,
            descriptor,
            move |host| CalmSynth::new_shared(host, effect),
            CalmSynth::new_main_thread,
        ))
    }
}

/// The plugin file's entry.
pub struct CalmSynthEntry {
    factory: PluginFactoryWrapper<Factory>,
}

impl clack_plugin::entry::Entry for CalmSynthEntry {
    fn new(_bundle_path: Option<&CStr>) -> Result<Self, EntryLoadError> {
        Ok(Self { factory: PluginFactoryWrapper::new(Factory::new()) })
    }

    fn declare_factories<'a>(&'a self, builder: &mut EntryFactories<'a>) {
        builder.register_factory(&self.factory);
    }
}

impl CalmSynth {
    fn new_shared(host: HostSharedHandle, effect: bool) -> Result<Instance, PluginError> {
        // SAFETY: the host outlives the plugin instance, as CLAP has it, and the link, the only
        // other thread that uses the handle, is joined when the main thread's side is dropped,
        // before the instance goes; so the handle is never used past the host's lifetime, which
        // the 'static only stands in for.
        let host_for_link: HostSharedHandle<'static> = unsafe { std::mem::transmute(host) };
        Ok(Instance {
            link: Arc::new(Shared {
                editing: Mutex::new(None),
                stopping: AtomicBool::new(false),
                instance: instance_name(),
                loaded: Mutex::new(None),
                running: Running::default(),
                readings: Mutex::new(None),
                unsound: Mutex::new(None),
                velocity_add: Arc::new(AtomicI32::new(0)),
                safety: Default::default(),
                tempo: Arc::new(AtomicU32::new((calmsynth_engine::SYNC_TEMPO as f32).to_bits())),
                host: Some(host_for_link),
                params: Arc::new(Params::default()),
                from_host: Mutex::new(None),
                effect,
                preview: Default::default(),
                told_revision: AtomicU64::new(link::NOT_TOLD),
                state_stale: AtomicBool::new(false),
                // Asked once to begin with: a host need not say its track has changed.
                track_changed: AtomicBool::new(true),
                track_name: Mutex::new(None),
            }),
            macro_of: (0..MACROS).map(|index| (macro_id(index), index)).collect(),
            job: AtomicPtr::new(std::ptr::null_mut()),
            thread_pool: host.get_extension::<HostThreadPool>(),
            host_latency: host.get_extension::<HostLatency>(),
            host_state: host.get_extension::<HostState>(),
            host_track_info: host.get_extension::<HostTrackInfo>(),
            host: [host.name(), host.version()]
                .into_iter()
                .flatten()
                .map(|part| part.to_string_lossy().into_owned())
                .collect::<Vec<_>>()
                .join(" "),
        })
    }

    fn new_main_thread<'a>(
        host: HostMainThreadHandle<'a>,
        shared: &'a Instance,
    ) -> Result<MainThread<'a>, PluginError> {
        Ok(MainThread { host, instance: shared, link: None, latency: 0 })
    }
}

/// The plugin on the host's main thread.
pub struct MainThread<'a> {
    host: HostMainThreadHandle<'a>,
    instance: &'a Instance,
    link: Option<std::thread::JoinHandle<()>>,
    /// How many samples late the patch's output is, as the host is told.
    latency: u32,
}

impl<'a> PluginMainThread<'a, Instance> for MainThread<'a> {
    /// Asked for by the link (link::Shared::tell_host_of_params) where the parameters' names,
    /// hiddenness, or values have changed other than by the host's hand.
    fn on_main_thread(&mut self) {
        // The patch has changed since the host last saved or loaded it: its saved state is
        // stale (link::Shared::tell_host_of_patch).
        if self.instance.link.state_stale.swap(false, Ordering::Relaxed) {
            if let Some(mut host_state) = self.instance.host_state {
                host_state.mark_dirty(&self.host);
            }
        }
        self.hear_track();
        let params = &self.instance.link.params;
        let mut flags = ParamRescanFlags::empty();
        if params.info_changed.swap(false, Ordering::Relaxed) {
            // A macro's range changes the words the host shows for it as well as its default.
            flags |= ParamRescanFlags::INFO | ParamRescanFlags::TEXT;
        }
        if params.values_changed.swap(false, Ordering::Relaxed) {
            flags |= ParamRescanFlags::VALUES;
        }
        if flags.is_empty() {
            return;
        }
        log(&format!("the host rescans the parameters: {flags:?}"));
        if let Some(host_params) = self.host.get_extension::<HostParams>() {
            host_params.rescan(&mut self.host, flags);
        }
    }
}

impl MainThread<'_> {
    /// Takes the name of the host's track for the instance's, where the host has said its track
    /// changed, or has not yet been asked (Rory, 9 December 2026: a host with a track for every
    /// instance should not leave each to be named by hand). A name the player gave is kept
    /// (`Editing::name_from_track`); with no patch yet, the asking waits for one.
    fn hear_track(&mut self) {
        let link = &self.instance.link;
        if !link.track_changed.load(Ordering::Relaxed) {
            return;
        }
        let Some(track_info) = self.instance.host_track_info else {
            link.track_changed.store(false, Ordering::Relaxed);
            return;
        };
        let mut buffer = TrackInfoBuffer::new();
        let name = track_info
            .get(&mut self.host, &mut buffer)
            .and_then(|info| info.name().map(|name| String::from_utf8_lossy(name).trim().to_string()))
            .filter(|name| !name.is_empty());
        let mut editing = link.editing.lock().expect("never poisoned");
        let Some(editing) = editing.as_mut() else { return };
        link.track_changed.store(false, Ordering::Relaxed);
        let Some(name) = name else { return };
        let mut before = link.track_name.lock().expect("never poisoned");
        let revision = editing.revision;
        if editing.name_from_track(&name, before.as_deref()) {
            *before = Some(name);
            // The host named it: that is no change the host needs telling of, so a host that
            // knew the patch as it was knows it still.
            let _ =
                link.told_revision.compare_exchange(revision, editing.revision, Ordering::Relaxed, Ordering::Relaxed);
        }
    }
}

impl PluginTrackInfoImpl for MainThread<'_> {
    fn changed(&self) {
        self.instance.link.track_changed.store(true, Ordering::Relaxed);
        if let Some(host) = &self.instance.link.host {
            host.request_callback();
        }
    }
}

impl Drop for MainThread<'_> {
    fn drop(&mut self) {
        self.instance.link.stopping.store(true, Ordering::Relaxed);
        self.instance.link.preview.shut();
        if let Some(link) = self.link.take() {
            let _ = link.join();
        }
    }
}

/// A name for this instance that no other running at the same time will have.
fn instance_name() -> String {
    // A host with a controller of its own names each instance, to know which is which
    // (CONTROLLER_INSTANCE).
    if let Some(named) = std::env::var(CONTROLLER_INSTANCE).ok().filter(|name| !name.trim().is_empty()) {
        return named;
    }
    let nanos =
        std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0, |since| since.as_nanos() as u64);
    let place = &nanos as *const u64 as u64;
    format!("{:016x}", nanos ^ place.rotate_left(32))
}

/// The environment variable by which a host with a controller of its own built in, as Music
/// Editor has (Rory, 9 December 2026), says which socket its instances are to connect to, in
/// place of the controller's (`protocol::socket_path`). Read as an instance is first activated,
/// so a host sets it, makes and activates the instance, and may then set it otherwise.
const CONTROLLER_SOCKET: &str = "CALMSYNTH_CONTROLLER";

/// The environment variable by which such a host names the instance it is about to make, as its
/// hello will name it; read as the instance is made.
const CONTROLLER_INSTANCE: &str = "CALMSYNTH_INSTANCE";

/// Where this instance's controller listens: the host's own where it names one, else the
/// controller's.
fn controller_socket() -> Option<std::path::PathBuf> {
    std::env::var_os(CONTROLLER_SOCKET)
        .filter(|path| !path.is_empty())
        .map(std::path::PathBuf::from)
        .or_else(calmsynth_protocol::socket_path)
}

/// The plugin on the audio thread.
pub struct Processor<'a> {
    host: HostAudioProcessorHandle<'a>,
    instance: &'a Instance,
    engine: Engine,
    sample_rate: f64,
    /// Samples since the first of the voices now sounding began, 0 where none is: where in a
    /// sound a block fell, for the controller to say of one that went over its time.
    sounding_for: u64,
    /// Samples since the output last had a sound in it, for knowing a block slow only because
    /// the host let the plugin's threads sleep through a silence.
    quiet_for: u64,
    /// What was played in the block being made, gathered before it is made. Its room is made
    /// when the plugin is activated, and it never grows on the audio thread.
    played: Vec<Event>,
    /// What each macro was last sent to the engine as, so that a value set off the audio thread
    /// is sent when it is next processed.
    sent: Box<[f32]>,
    /// The host's tempo as it was last sent to the engine, in beats a minute.
    tempo_sent: f32,
    /// New plans and rests set from the editing side, and old plans back to it.
    plans: rtrb::Consumer<ToAudio>,
    finished: rtrb::Producer<Box<Handover>>,
    /// What the patch's probes said, on its way to the link.
    readings: rtrb::Producer<Reading>,
    /// Modules the engine found unsound, for the link to build anew.
    unsound: rtrb::Producer<calmsynth_engine::ModuleId>,
    /// Keys a client of the controller plays, and when.
    to_play: rtrb::Consumer<playing::ToPlay>,
    schedule: playing::Schedule,
    /// Values the host set for slots, for the link to put into the patch.
    from_host: rtrb::Producer<(u32, f32)>,
    /// The level tone (crate::safety), and its block, as long as the longest the host asks for.
    tone: safety::LevelTone,
    tone_out: Vec<f32>,
    /// What the host sent in over the block, each channel in order the engine's, copied out of
    /// the host's buffers so that the output may be written while it is read. Its room is made
    /// for the largest block when the plugin is activated.
    input: Vec<Vec<f32>>,
    /// A file's preview, added to the output (crate::preview).
    preview: preview::Player,
}

impl Processor<'_> {
    /// Takes up a value the host set: a slot's, into the engine where it is a rest, and to the
    /// link for the patch; or a macro's, which is said back.
    fn hear_host_param(&mut self, id: u32, value: f64) -> Option<usize> {
        if let Some(slot) = slot_of_id(id) {
            let params = &self.instance.link.params;
            let x = value as f32;
            params.set_value(slot, x);
            if let Some((input, value)) = params.rest_target(slot, x) {
                self.engine.set_rest(input, value);
            }
            let _ = self.from_host.push((slot as u32, x));
            return None;
        }
        self.instance.hear_param(id, value)
    }
}

impl<'a> PluginAudioProcessor<'a, Instance, MainThread<'a>> for Processor<'a> {
    /// Builds the patch for the host's rate, on the main thread.
    fn activate(
        host: HostAudioProcessorHandle<'a>,
        main_thread: &mut MainThread<'a>,
        instance: &'a Instance,
        audio_config: PluginAudioConfiguration,
    ) -> Result<Self, PluginError> {
        let config = EngineConfig::at(audio_config.sample_rate);
        let tasks = if instance.thread_pool.is_some() { tasks_wanted() } else { 1 };
        log(&format!(
            "activated at {} Hz, blocks of up to {} samples; {}",
            audio_config.sample_rate,
            audio_config.max_frames_count,
            match instance.thread_pool {
                Some(_) => format!("the host has a thread pool, and the voices go in {tasks} tasks"),
                None => "the host has no thread pool".into(),
            }
        ));
        let shared = &instance.link;
        let loaded = shared.loaded.lock().expect("never poisoned").take();
        let mut editing = shared.editing.lock().expect("never poisoned");
        // The patch outlives a change of rate; the planner and the plans in flight do not. A
        // patch the host has just loaded replaces it.
        let before = editing.take();
        let revision = before.as_ref().map_or(0, |before| before.revision + 1);
        // Activating again counts the revision on without changing the patch: a host that knew
        // of the patch as it was knows of it still, and one yet to be told of a change is told.
        if let Some(before) = &before {
            let _ = shared.told_revision.compare_exchange(
                before.revision,
                revision,
                Ordering::Relaxed,
                Ordering::Relaxed,
            );
        }
        // A patch kept through a change of rate is as unsaved as it was; any other is as saved.
        let saved_revision = before.as_ref().map_or(revision, |before| before.saved_revision + 1);
        let from_host = loaded.and_then(|(saved, slots)| match calmsynth_patchfile::load(&saved) {
            Ok(document) => Some((document, (saved.name.clone(), saved.about()), slots)),
            Err(error) => {
                log(&format!("the saved patch could not be loaded: {error}"));
                None
            }
        });
        // What its tables were before their changes goes with the patch, and not with one loaded.
        let from_host_too = from_host.is_some();
        let (document, (name, about), tables_before) = match (from_host, before) {
            (Some((document, credit, slots)), _) => {
                shared.params.restore(&slots, &document);
                (document, credit, Default::default())
            }
            (None, Some(before)) => (before.document, (before.name, before.about), before.tables_before),
            (None, None) => {
                // The init patch's macros go where it had them, as a patch file's do.
                let (document, about, macros) = patch::starting(shared.effect);
                for (number, value) in macros {
                    if (1..=calmsynth_engine::MACROS).contains(&number) && value.is_finite() {
                        shared.params.move_macro(number - 1, value);
                    }
                }
                (document, (None, about), Default::default())
            }
        };
        shared.params.reconcile(&document);
        let mut planner = Planner::with_tasks(config, tasks);
        let mut engine = Engine::new();
        // What the host plays is heard: never louder than full scale (docs/engine/safety.md).
        engine.set_safety(true);
        engine.set_time_seed(time_seed());
        engine.install(planner.plan(&document));
        let latency = engine.latency() as u32;
        // A latency change is announced while the plugin is being activated, CLAP's rule; an
        // edit that changes it while the plugin runs asks for this activation (link::Shared::
        // restart_if_later), and the host reads the new value once it is told.
        if latency != main_thread.latency {
            log(&format!("the latency is {latency} samples, told {}", main_thread.latency));
            main_thread.latency = latency;
            if let Some(host_latency) = instance.host_latency {
                host_latency.changed(&mut main_thread.host);
            }
        }
        *shared.running.setup.lock().expect("never poisoned") = Setup {
            host: instance.host.clone(),
            sample_rate: audio_config.sample_rate,
            largest_block: audio_config.max_frames_count,
            latency: main_thread.latency,
            thread_pool: instance.thread_pool.is_some(),
        };
        let (to_audio, plans) = rtrb::RingBuffer::new(TO_AUDIO_WAITING);
        let (finished, returned) = rtrb::RingBuffer::new(PLANS_IN_FLIGHT);
        let (readings, to_send) = rtrb::RingBuffer::new(READINGS_WAITING);
        let (unsound, found_unsound) = rtrb::RingBuffer::new(UNSOUND_WAITING);
        let (sends_to_play, to_play) = rtrb::RingBuffer::new(playing::MOST_WAITING);
        let (from_host, heard_from_host) = rtrb::RingBuffer::new(FROM_HOST_WAITING);
        *shared.readings.lock().expect("never poisoned") = Some(to_send);
        *shared.unsound.lock().expect("never poisoned") = Some(found_unsound);
        *shared.from_host.lock().expect("never poisoned") = Some(heard_from_host);
        *editing = Some(Editing {
            document,
            planner,
            revision,
            saved_revision: if from_host_too { revision } else { saved_revision },
            init_path: calmsynth_protocol::init_patch_path(),
            name,
            about,
            velocity_add: Arc::clone(&shared.velocity_add),
            safety: Arc::clone(&shared.safety),
            tempo: Arc::clone(&shared.tempo),
            to_audio,
            returned,
            to_play: sends_to_play,
            latency: latency as usize,
            params: Arc::clone(&shared.params),
            moved: Vec::new(),
            tables_before,
            last_roll: Vec::new(),
            code_folder: None,
        });
        drop(editing);
        shared.tell_host_of_params();
        main_thread.hear_track();
        if main_thread.link.is_none() {
            let shared = Arc::clone(shared);
            if let Some(path) = controller_socket() {
                main_thread.link = std::thread::Builder::new()
                    .name("CalmSynth link".into())
                    .spawn(move || link::run(shared, path))
                    .ok();
            }
        }
        Ok(Self {
            host,
            instance,
            engine,
            sample_rate: audio_config.sample_rate,
            sounding_for: 0,
            quiet_for: 0,
            played: Vec::with_capacity(MOST_EVENTS),
            sent: vec![f32::NAN; MACROS].into_boxed_slice(),
            tempo_sent: f32::NAN,
            plans,
            finished,
            readings,
            unsound,
            to_play,
            schedule: playing::Schedule::default(),
            from_host,
            tone: safety::LevelTone::default(),
            tone_out: vec![0.0; audio_config.max_frames_count as usize],
            input: vec![vec![0.0; audio_config.max_frames_count as usize]; calmsynth_engine::HOST_INPUT_CHANNELS],
            preview: shared.preview.activated(audio_config.sample_rate),
        })
    }

    /// The one moment CLAP allows the parameters' order to change: named macros go to the top
    /// of the host's list, by a full rescan.
    fn deactivate(self, main_thread: &mut MainThread<'a>) {
        let params = &self.instance.link.params;
        if params.reorder(None) {
            log("deactivated: the parameters' order changed, and the host rescans them all");
            if let Some(host_params) = main_thread.host.get_extension::<HostParams>() {
                host_params.rescan(&mut main_thread.host, ParamRescanFlags::ALL);
            }
        }
    }

    fn process(&mut self, process: Process, mut audio: Audio, events: Events) -> Result<ProcessStatus, PluginError> {
        let started = std::time::Instant::now();
        let _flushed = FlushDenormals::new();
        // Plans the editing side has made, and rests set, taken up in order; what each plan
        // replaces goes back. A rest moves from the block's first sample.
        while let Ok(item) = self.plans.pop() {
            match item {
                ToAudio::Plan(plan) => {
                    if let Some(before) = self.engine.install(plan) {
                        if let Err(rtrb::PushError::Full(before)) = self.finished.push(before) {
                            // Only if the editing side has stopped emptying the queue; kept
                            // rather than freed here.
                            std::mem::forget(before);
                        }
                    }
                }
                ToAudio::Rest { input, value, slot } => {
                    self.engine.set_rest(input, value);
                    // The host is told of a rest the controller set where a slot has it.
                    if let Some(slot) = slot {
                        let x = f64::from(self.instance.link.params.value(slot));
                        let event =
                            ParamValueEvent::new(0, ClapId::new(slot_id(slot)), Pckn::match_all(), x, Cookie::empty());
                        let _ = events.output.try_push(event);
                    }
                }
            }
        }
        let block = audio.frames_count() as usize;
        self.played.clear();
        // Macros set off the audio thread since it last ran, at the block's start; the host is
        // told of those the controller set, or a range changed.
        for (index, sent) in self.sent.iter_mut().enumerate() {
            let value = self.instance.macro_value(index);
            if self.instance.link.params.take_macro_to_tell(index) {
                let event = ParamValueEvent::new(
                    0,
                    ClapId::new(macro_id(index)),
                    Pckn::match_all(),
                    f64::from(value),
                    Cookie::empty(),
                );
                let _ = events.output.try_push(event);
            }
            if value.to_bits() != sent.to_bits() {
                *sent = value;
                self.played.push(Event { at: 0, played: Played::Macro { index, value } });
            }
        }
        // The host's tempo at the block's start, where it has one and it changed; a change within
        // the block comes among its events.
        if let Some(tempo) = process.transport.and_then(tempo_of) {
            if tempo.to_bits() != self.tempo_sent.to_bits() {
                self.tempo_sent = tempo;
                self.instance.link.tempo.store(tempo.to_bits(), Ordering::Relaxed);
                self.played.push(Event { at: 0, played: Played::Tempo { bpm: tempo } });
            }
        }
        // Where the host's song is at the block's start, every block: the engine takes it only
        // where it is not where the song had got to (Transport::told).
        if let Some(position) = process.transport.and_then(position_of) {
            self.played.push(Event { at: 0, played: position });
        }
        // What the instance adds to the velocity of every note the host plays, for the block.
        let velocity_add = self.instance.link.velocity_add.load(Ordering::Relaxed);
        for event in events.input {
            let at = (event.header().time() as usize).min(block.saturating_sub(1));
            let played = match event.as_core_event() {
                Some(CoreEventSpace::Transport(transport)) => match tempo_of(transport) {
                    Some(tempo) if tempo.to_bits() != self.tempo_sent.to_bits() => {
                        self.tempo_sent = tempo;
                        self.instance.link.tempo.store(tempo.to_bits(), Ordering::Relaxed);
                        Played::Tempo { bpm: tempo }
                    }
                    _ => continue,
                },
                // A note for every key at once is not something a key can play, and is left.
                Some(CoreEventSpace::NoteOn(note)) => match note.key() {
                    Match::Specific(key) if key < 128 => Played::Pressed {
                        key: key as u8,
                        velocity: with_velocity_added(note.velocity() as f32, velocity_add),
                    },
                    _ => continue,
                },
                Some(CoreEventSpace::NoteOff(note)) => match note.key() {
                    Match::Specific(key) if key < 128 => Played::Released { key: key as u8 },
                    _ => continue,
                },
                // The host's pressure on one note, where it says which key.
                Some(CoreEventSpace::NoteExpression(expression)) => {
                    match (expression.expression_type(), expression.key()) {
                        (Some(NoteExpressionType::Pressure), Match::Specific(key)) if key < 128 => {
                            Played::KeyPressure { key: key as u8, value: expression.value() as f32 }
                        }
                        _ => continue,
                    }
                }
                Some(CoreEventSpace::Midi(midi)) => {
                    let [status, key, velocity] = midi.data();
                    let channel = (status & 0x0F) + 1;
                    match status & 0xF0 {
                        0x90 if velocity > 0 => Played::Pressed {
                            key: key & 0x7F,
                            velocity: with_velocity_added(f32::from(velocity) / 127.0, velocity_add),
                        },
                        0x80 | 0x90 => Played::Released { key: key & 0x7F },
                        // The sustain pedal, controller 64, down from 64 up, is a controller too.
                        0xB0 => {
                            if key == 64 && self.played.len() < MOST_EVENTS {
                                self.played.push(Event { at, played: Played::Pedal { down: velocity >= 64 } });
                            }
                            Played::Controller { channel, number: key, value: velocity }
                        }
                        0xA0 => Played::KeyPressure { key: key & 0x7F, value: f32::from(velocity & 0x7F) / 127.0 },
                        0xD0 => Played::Aftertouch { value: f32::from(key & 0x7F) / 127.0 },
                        0xE0 => Played::Bend { value: bend_of(key, velocity) },
                        _ => continue,
                    }
                }
                Some(CoreEventSpace::ParamValue(param)) => {
                    let Some(id) = param.param_id() else { continue };
                    let Some(index) = self.hear_host_param(id.get(), param.value()) else {
                        continue;
                    };
                    let value = self.instance.macro_value(index);
                    self.sent[index] = value;
                    Played::Macro { index, value }
                }
                _ => continue,
            };
            if self.played.len() < MOST_EVENTS {
                self.played.push(Event { at, played });
            }
        }
        // Keys a client plays, at their samples.
        while let Ok(sent) = self.to_play.pop() {
            self.schedule.take(sent, self.sample_rate, &mut self.played, MOST_EVENTS);
        }
        self.schedule.due(block, &mut self.played, MOST_EVENTS);
        // The host's events come in order of time, and a client's in theirs; the macros set
        // beforehand are at 0.
        self.played.sort_by_key(|event| event.at);

        // What the host sent in: each port's channels, as many as it gave, copied; any it did not
        // give are silence. A block longer than the host said it would ask for is not copied past
        // the room made, and what is past it is silence too.
        // Each port the host is shown goes to the engine's port it is; the effect's main input is
        // its channels 1 and 2 as well.
        let copied = block.min(self.input.first().map_or(0, Vec::len));
        let effect = self.instance.link.effect;
        for (port_index, shown) in input_ports(effect).iter().enumerate() {
            let port = audio.input_port(port_index);
            let channels = port.as_ref().and_then(|port| port.channels().ok()).and_then(|channels| channels.into_f32());
            for side in 0..2 {
                let into = &mut self.input[shown.engine * 2 + side];
                let from = channels.as_ref().and_then(|channels| channels.channel(side as u32));
                match from {
                    Some(from) => {
                        let length = copied.min(from.len());
                        into[..length].copy_from_slice(&from[..length]);
                        into[length..copied].fill(0.0);
                    }
                    None => into[..copied].fill(0.0),
                }
            }
        }
        if effect {
            for side in 0..2 {
                let (main, rest) = self.input.split_at_mut(CHANNELS_1_AND_2 * 2);
                rest[side][..copied].copy_from_slice(&main[side][..copied]);
            }
        }
        let mut peaks = [0.0f32; INPUT_PORTS];
        for (port, peak) in peaks.iter_mut().enumerate() {
            for channel in &self.input[port * 2..port * 2 + 2] {
                *peak = channel[..copied].iter().fold(*peak, |most, sample| most.max(sample.abs()));
            }
        }
        self.instance.link.running.count_inputs(peaks);
        let mut sent = [&[][..]; calmsynth_engine::HOST_INPUT_CHANNELS];
        for (channel, samples) in sent.iter_mut().zip(&self.input) {
            *channel = &samples[..copied];
        }

        let mut port = audio.output_port(0).ok_or(PluginError::Message("no output port"))?;
        let mut channels = port.channels()?.into_f32().ok_or(PluginError::Message("the output is not f32"))?;
        let (mut left, mut right) = channels.split_at_mut(1);
        let left = left.channel_mut(0).ok_or(PluginError::Message("no left channel"))?;
        let right = right.channel_mut(0).ok_or(PluginError::Message("no right channel"))?;
        let safety = &self.instance.link.safety;
        let limiting = safety.limiting();
        self.engine.set_limiting(limiting);
        match self.instance.thread_pool {
            Some(pool) if self.engine.shards() > 1 => {
                let parallel = HostPool { host: RefCell::new(&mut self.host), pool, instance: self.instance };
                self.engine.process_with_input(&self.played, &sent, left, right, &parallel);
            }
            _ => self.engine.process_with_input(&self.played, &sent, left, right, &Serial),
        }
        // Readings the link sends on; with the queue full, the rest are dropped.
        let (readings, _) = self.engine.take_readings();
        for reading in readings {
            let _ = self.readings.push(reading);
        }
        // Modules found unsound, for the link to build anew; with the queue full, the rest are
        // told of again in a second.
        for module in self.engine.take_unsound() {
            let _ = self.unsound.push(module);
        }
        // A sample that is not a number, or infinite, is silence, for the host's sake.
        let mut peak = 0.0f32;
        for sample in left.iter_mut().chain(right.iter_mut()) {
            if !sample.is_finite() {
                *sample = 0.0;
            }
            peak = peak.max(sample.abs());
        }
        // A file's preview, made elsewhere, beside the patch's own sound: after the peak for
        // idleness, and never over full scale while the limiter is on.
        self.preview.mix(&self.instance.link.preview, left, right);
        if limiting {
            for sample in left.iter_mut().chain(right.iter_mut()) {
                *sample = sample.clamp(-1.0, 1.0);
            }
        }
        // The level tone, from the output before the limiter; mixed into the main output after
        // the limiter, and after the peak for idleness, or on the second output alone
        // (docs/engine/safety.md, section 4). Off, it is silent and starts again from nothing.
        let tone = safety.tone();
        let output_peak = self.engine.take_output_peak();
        let toned = block.min(self.tone_out.len());
        if tone == calmsynth_protocol::Tone::Off {
            self.tone = safety::LevelTone::default();
            self.tone_out.fill(0.0);
        } else {
            self.tone.run(output_peak, &mut self.tone_out[..toned], self.sample_rate);
            self.tone_out[toned..].fill(0.0);
        }
        if tone == calmsynth_protocol::Tone::Main {
            for side in [left, right] {
                for (sample, add) in side.iter_mut().zip(self.tone_out.iter()) {
                    *sample += add;
                    // Never over full scale while the limiter is on, the tone and all.
                    if limiting {
                        *sample = sample.clamp(-1.0, 1.0);
                    }
                }
            }
        }
        if let Some(mut own) = audio.output_port(1)
            && let Ok(channels) = own.channels()
            && let Some(mut channels) = channels.into_f32()
        {
            for index in 0..channels.channel_count() {
                if let Some(channel) = channels.channel_mut(index) {
                    let length = channel.len().min(self.tone_out.len());
                    if tone == calmsynth_protocol::Tone::Own {
                        channel[..length].copy_from_slice(&self.tone_out[..length]);
                        channel[length..].fill(0.0);
                    } else {
                        channel.fill(0.0);
                    }
                }
            }
        }
        // Silent, under 24 bits, after two seconds of silence: a block slow now is the host's
        // waking its threads, and not worth a word (Rory, 4 October 2026).
        let silent = peak < QUIET;
        let idle = silent && self.quiet_for as f64 >= IDLE_AFTER_SECONDS * self.sample_rate;
        self.quiet_for = if silent { self.quiet_for + block as u64 } else { 0 };
        let running = &self.instance.link.running;
        running.tasks.store(self.engine.shards() as u32, Ordering::Relaxed);
        running.voices.store(self.engine.voices() as u32, Ordering::Relaxed);
        running.sounding.store(self.engine.sounding() as u32, Ordering::Relaxed);
        running.memory.store(self.engine.memory() as u64, Ordering::Relaxed);
        let sounding = self.engine.sounding() as u32;
        let after = (self.sounding_for > 0).then(|| self.sounding_for as f64 / self.sample_rate);
        self.sounding_for = if sounding > 0 { self.sounding_for + block as u64 } else { 0 };
        running.count_block(started.elapsed(), block, self.sample_rate, after, sounding, idle);
        Ok(ProcessStatus::Continue)
    }
}

impl PluginAudioPortsImpl for MainThread<'_> {
    fn count(&mut self, is_input: bool) -> u32 {
        if is_input { input_ports(self.instance.link.effect).len() as u32 } else { 2 }
    }

    fn get(&mut self, index: u32, is_input: bool, writer: &mut AudioPortInfoWriter) {
        if is_input {
            // Each stereo; the host chooses what reaches each, as REAPER's pins do. Only the
            // effect's main input is the main: CLAP has the main port first, and the
            // instrument's first is channels 1 and 2.
            let effect = self.instance.link.effect;
            if let Some(port) = input_ports(effect).get(index as usize) {
                writer.set(&AudioPortInfo {
                    id: ClapId::new(port.id),
                    name: port.name,
                    channel_count: 2,
                    flags: if effect && port.engine == 0 { AudioPortFlags::IS_MAIN } else { AudioPortFlags::empty() },
                    port_type: Some(AudioPortType::STEREO),
                    in_place_pair: None,
                });
            }
        } else if index == 0 {
            writer.set(&AudioPortInfo {
                id: ClapId::new(0),
                name: b"Output",
                channel_count: 2,
                flags: AudioPortFlags::IS_MAIN,
                port_type: Some(AudioPortType::STEREO),
                in_place_pair: None,
            });
        } else if index == 1 {
            // The level tone's own, never part of the sound: silent unless the controller's
            // safety dialog puts the tone here (docs/engine/safety.md, section 4).
            writer.set(&AudioPortInfo {
                id: ClapId::new(1),
                name: b"Level tone",
                channel_count: 2,
                flags: AudioPortFlags::empty(),
                port_type: Some(AudioPortType::STEREO),
                in_place_pair: None,
            });
        }
    }
}

impl PluginNotePortsImpl for MainThread<'_> {
    fn count(&mut self, is_input: bool) -> u32 {
        if is_input { 1 } else { 0 }
    }

    fn get(&mut self, index: u32, is_input: bool, writer: &mut NotePortInfoWriter) {
        if is_input && index == 0 {
            writer.set(&NotePortInfo {
                id: ClapId::new(0),
                name: b"Notes",
                preferred_dialect: Some(NoteDialect::Clap),
                supported_dialects: NoteDialects::CLAP | NoteDialects::MIDI,
            });
        }
    }
}

impl PluginLatencyImpl for MainThread<'_> {
    fn get(&mut self) -> u32 {
        self.latency
    }
}

/// The parameters as the host counts them: every macro first, then every slot (params.rs).
impl PluginMainThreadParams for MainThread<'_> {
    fn count(&mut self) -> u32 {
        (MACROS + POOL) as u32
    }

    fn get_info(&mut self, index: u32, info: &mut ParamInfoWriter) {
        let index = index as usize;
        let params = &self.instance.link.params;
        let table = params.table.lock().expect("never poisoned");
        let Some(&entry) = table.order.get(index) else {
            return;
        };
        if let Entry::Macro(index) = entry {
            // A macro is shown while a module reads it, by that module's name; one from -1 to 1
            // rests in the middle of the host's travel.
            let default_value = if table.macro_bipolar[index] { 0.5 } else { 0.0 };
            let (name, flags) = match &table.macro_names[index] {
                Some(name) => (name.clone(), ParamInfoFlags::IS_AUTOMATABLE),
                None => (format!("Macro {}", index + 1), ParamInfoFlags::IS_AUTOMATABLE | ParamInfoFlags::IS_HIDDEN),
            };
            info.set(&ParamInfo {
                id: ClapId::new(macro_id(index)),
                flags,
                cookie: Default::default(),
                name: name.as_bytes(),
                module: b"",
                min_value: 0.0,
                max_value: 1.0,
                default_value,
            });
            return;
        }
        let Entry::Slot(slot) = entry else { return };
        let (name, flags, default) = match &table.slots[slot] {
            Some(entry) => (entry.name.clone(), ParamInfoFlags::IS_AUTOMATABLE, f64::from(entry.default)),
            None => (format!("unused {}", slot + 1), ParamInfoFlags::IS_AUTOMATABLE | ParamInfoFlags::IS_HIDDEN, 0.0),
        };
        info.set(&ParamInfo {
            id: ClapId::new(slot_id(slot)),
            flags,
            cookie: Default::default(),
            name: name.as_bytes(),
            module: b"",
            min_value: 0.0,
            max_value: 1.0,
            default_value: default,
        });
    }

    fn get_value(&mut self, id: ClapId) -> Option<f64> {
        if let Some(slot) = slot_of_id(id.get()) {
            return Some(f64::from(self.instance.link.params.value(slot)));
        }
        let index = *self.instance.macro_of.get(&id.get())?;
        Some(f64::from(self.instance.macro_value(index)))
    }

    fn value_to_text(&mut self, id: ClapId, value: f64, writer: &mut ParamDisplayWriter) -> std::fmt::Result {
        if let Some(slot) = slot_of_id(id.get()) {
            let table = self.instance.link.params.table.lock().expect("never poisoned");
            let Some(entry) = &table.slots[slot] else {
                return Err(std::fmt::Error);
            };
            return write!(writer, "{}", entry.text(value as f32));
        }
        let Some(&index) = self.instance.macro_of.get(&id.get()) else {
            return Err(std::fmt::Error);
        };
        let heard = self.instance.link.params.macro_heard(index, value as f32);
        write!(writer, "{heard:.3}")
    }

    fn text_to_value(&mut self, id: ClapId, text: &CStr) -> Option<f64> {
        let text = text.to_str().ok()?;
        if let Some(slot) = slot_of_id(id.get()) {
            let table = self.instance.link.params.table.lock().expect("never poisoned");
            let entry = table.slots[slot].as_ref()?;
            return entry.from_text(text).map(f64::from);
        }
        let &index = self.instance.macro_of.get(&id.get())?;
        let heard: f32 = text.trim().parse().ok()?;
        // The words are what the module gives out; the host's value is found from them.
        let (zero, one) =
            (self.instance.link.params.macro_heard(index, 0.0), self.instance.link.params.macro_heard(index, 1.0));
        Some(f64::from(((heard - zero) / (one - zero)).clamp(0.0, 1.0)))
    }

    /// Values the host sets while the plugin is not processing: a slot's goes into the patch
    /// here, on the main thread, and to the audio thread from there.
    fn flush(&mut self, input: &InputEvents, _output: &mut OutputEvents) {
        let shared = &self.instance.link;
        let mut edited = false;
        for event in input {
            let Some(CoreEventSpace::ParamValue(param)) = event.as_core_event() else {
                continue;
            };
            let Some(id) = param.param_id() else { continue };
            if let Some(slot) = slot_of_id(id.get()) {
                let x = param.value() as f32;
                shared.params.set_value(slot, x);
                if let Some(editing) = shared.editing.lock().expect("never poisoned").as_mut() {
                    edited |= editing.hear_host(slot, x, false) == editing::Heard::Setting;
                }
            } else {
                self.instance.hear_param(id.get(), param.value());
            }
        }
        if edited {
            if let Some(editing) = shared.editing.lock().expect("never poisoned").as_mut() {
                editing.revision += 1;
            }
        }
    }
}

impl PluginAudioProcessorParams for Processor<'_> {
    fn flush(&mut self, input: &InputEvents, _output: &mut OutputEvents) {
        // Taken up here: a slot's rest into the engine now, and a macro's when it next
        // processes.
        for event in input {
            if let Some(CoreEventSpace::ParamValue(param)) = event.as_core_event() {
                if let Some(id) = param.param_id() {
                    self.hear_host_param(id.get(), param.value());
                }
            }
        }
    }
}

impl PluginStateImpl for MainThread<'_> {
    fn save(&mut self, output: &mut OutputStream) -> Result<(), PluginError> {
        let macros: Vec<f32> = (0..MACROS).map(|index| self.instance.macro_value(index)).collect();
        let slots = self
            .instance
            .link
            .editing
            .lock()
            .expect("never poisoned")
            .as_ref()
            .map(Editing::saved_slots)
            .or_else(|| {
                self.instance.link.loaded.lock().expect("never poisoned").as_ref().map(|(_, slots)| slots.clone())
            })
            .unwrap_or_default();
        output.write_all(&save_state(&self.instance.link.saved(), &macros, &slots))?;
        // What the host has just saved is not stale.
        let link = &self.instance.link;
        if let Some(editing) = link.editing.lock().expect("never poisoned").as_ref() {
            link.told_revision.store(editing.revision, Ordering::Relaxed);
        }
        link.state_stale.store(false, Ordering::Relaxed);
        Ok(())
    }

    fn load(&mut self, input: &mut InputStream) -> Result<(), PluginError> {
        let mut bytes = Vec::new();
        input.read_to_end(&mut bytes)?;
        let (patch, macros, slots) = load_state(&bytes).map_err(|error| {
            log(&format!("the host's saved state could not be read: {error}"));
            PluginError::Message("the saved state could not be read")
        })?;
        for (index, value) in macros.into_iter().enumerate() {
            self.instance.set_macro(index, value);
        }
        if let Some(saved) = patch {
            // The patch the host loads is the one it has: no change to tell it of.
            self.instance.link.told_revision.store(link::NOT_TOLD, Ordering::Relaxed);
            self.instance.link.state_stale.store(false, Ordering::Relaxed);
            let mut editing = self.instance.link.editing.lock().expect("never poisoned");
            match editing.as_mut() {
                // Active: the patch is played at once.
                Some(editing) => {
                    if let Err(error) = editing.replace_with(&saved, &slots) {
                        log(&format!("the saved patch could not be loaded: {error}"));
                    }
                    self.instance.link.restart_if_later(editing);
                }
                // Not yet: activating takes it up.
                None => {
                    *self.instance.link.loaded.lock().expect("never poisoned") = Some((saved, slots));
                }
            }
        }
        let params = &self.instance.link.params;
        params.info_changed.store(false, Ordering::Relaxed);
        params.values_changed.store(false, Ordering::Relaxed);
        // Inactive, the order may be set now, from the patch as saved; active, a restart is
        // asked for where it must change, and the plugin being deactivated sets it.
        let inactive = self.instance.link.editing.lock().expect("never poisoned").is_none();
        let reordered = inactive
            && self
                .instance
                .link
                .loaded
                .lock()
                .expect("never poisoned")
                .as_ref()
                .is_some_and(|(saved, _)| params.reorder(Some(&Params::named_in(saved))));
        let flags = if reordered { ParamRescanFlags::ALL } else { ParamRescanFlags::INFO | ParamRescanFlags::VALUES };
        log(&format!(
            "state loaded, {}: the host rescans the parameters: {flags:?}",
            if inactive { "inactive" } else { "active" }
        ));
        if let Some(host_params) = self.host.get_extension::<HostParams>() {
            host_params.rescan(&mut self.host, flags);
        }
        Ok(())
    }
}

/// The plugin's state as the host keeps it, in NIH-plug's format, so that projects saved before
/// the move to clack still load and those saved since load in a build from before it: the length
/// of what follows, eight bytes little-endian, then JSON with the plugin's version, each macro not
/// at 0 by its parameter's name, the patch as a string of calmsynth-patchfile's JSON, and the
/// host's slots (params.rs), which a build from before leaves alone.
fn save_state(patch: &SavedPatch, macros: &[f32], slots: &[SavedSlot]) -> Vec<u8> {
    let params: serde_json::Map<String, serde_json::Value> = macros
        .iter()
        .enumerate()
        .filter(|&(_, &value)| value != 0.0)
        .map(|(index, &value)| (format!("macro{}", index + 1), serde_json::json!({ "f32": value })))
        .collect();
    let json = serde_json::json!({
        "version": env!("CARGO_PKG_VERSION"),
        "params": params,
        "fields": { "patch": calmsynth_patchfile::to_text(patch) },
        "slots": slots,
    });
    let text = serde_json::to_vec(&json).expect("JSON of plain values");
    let mut bytes = (text.len() as u64).to_le_bytes().to_vec();
    bytes.extend(text);
    bytes
}

/// What [`save_state`] wrote, or NIH-plug did: the patch, if there is one, every macro's
/// value, 0 where none is saved, and the slots, none where none were saved.
fn load_state(bytes: &[u8]) -> Result<(Option<SavedPatch>, Vec<f32>, Vec<SavedSlot>), String> {
    let length: [u8; 8] =
        bytes.get(..8).and_then(|length| length.try_into().ok()).ok_or("the state is shorter than its length")?;
    let length = usize::try_from(u64::from_le_bytes(length)).map_err(|_| "too long")?;
    let text = bytes.get(8..8usize.saturating_add(length)).ok_or("the state is shorter than it says")?;
    let json: serde_json::Value = serde_json::from_slice(text).map_err(|error| format!("not JSON: {error}"))?;
    let mut macros = vec![0.0; MACROS];
    if let Some(params) = json.get("params").and_then(|params| params.as_object()) {
        for (id, value) in params {
            let index = id
                .strip_prefix("macro")
                .and_then(|number| number.parse::<usize>().ok())
                .and_then(|number| number.checked_sub(1))
                .filter(|&index| index < MACROS);
            let value = value.get("f32").and_then(|value| value.as_f64());
            if let (Some(index), Some(value)) = (index, value) {
                macros[index] = (value as f32).clamp(0.0, 1.0);
            }
        }
    }
    let patch = match json.pointer("/fields/patch").and_then(|patch| patch.as_str()) {
        Some(patch) => Some(calmsynth_patchfile::from_text(patch)?),
        None => None,
    };
    let mut slots: Vec<SavedSlot> =
        json.get("slots").cloned().and_then(|slots| serde_json::from_value(slots).ok()).unwrap_or_default();
    // A slot names its module and its input as the patch's format named them; the patch is
    // brought to this format when it is loaded, and the slot's names with it.
    if let Some(patch) = &patch {
        for slot in &mut slots {
            if let Some(rest) = &mut slot.rest {
                *rest = calmsynth_patchfile::input_now(patch, &slot.module, rest).to_string();
            }
            slot.module = calmsynth_patchfile::module_now(patch, &slot.module);
        }
    }
    Ok((patch, macros, slots))
}

#[cfg(not(feature = "wrapped"))]
clack_export_entry!(CalmSynthEntry);

/// The entry under another name, for the macOS build (mac/CMakeLists.txt), whose own C entry
/// (mac/entry.cpp) hands it on and adds what clap-wrapper asks to make the Audio Units.
#[cfg(feature = "wrapped")]
#[allow(non_upper_case_globals, unsafe_code)]
#[unsafe(no_mangle)]
pub static calmsynth_clap_entry: clack_plugin::entry::EntryDescriptor = clack_plugin::clack_entry!(CalmSynthEntry);

/// Appends a line to CalmSynth's log, in the user's local application data. Never called on the
/// audio thread.
pub(crate) fn log(line: &str) {
    let Some(folder) = calmsynth_protocol::data_folder() else {
        return;
    };
    if std::fs::create_dir_all(&folder).is_err() {
        return;
    }
    let seconds = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0, |since| since.as_secs());
    if let Ok(mut file) = std::fs::OpenOptions::new().create(true).append(true).open(folder.join("log.txt")) {
        let _ = writeln!(file, "{seconds} {line}");
    }
}

/// Numbers too small to be normal taken as nothing while it lives: on the audio thread for a
/// block and on a thread of the host's pool for a task.
type FlushDenormals = calmsynth_dsp::denormals::Flushed;

#[cfg(test)]
mod tests {
    use calmsynth_engine::{Event, Played};

    use super::*;

    #[test]
    fn the_instrument_shows_channels_1_and_2_first_and_the_effect_its_main_input() {
        let engine_ports = |effect| input_ports(effect).iter().map(|port| port.engine).collect::<Vec<_>>();
        assert_eq!(engine_ports(false), [CHANNELS_1_AND_2, 0, 1, 2, 3]);
        assert_eq!(engine_ports(true), [0, 1, 2, 3]);
        assert_eq!(calmsynth_engine::modules::HOST_INPUT_PORTS[CHANNELS_1_AND_2], "channels 1 and 2");
        assert_eq!(INPUT_PORTS, calmsynth_engine::modules::HOST_INPUT_PORTS.len());
        // The ports' IDs are those they had before, so a host's routing of them is kept.
        for (effect, ids) in [(false, vec![5, 1, 2, 3, 4]), (true, vec![1, 2, 3, 4])] {
            assert_eq!(input_ports(effect).iter().map(|port| port.id).collect::<Vec<_>>(), ids);
        }
    }

    #[test]
    fn the_patch_the_plugin_starts_with_is_saved_and_loaded_to_the_bit() {
        let patch = calmsynth_editing::default_patch();
        let saved = calmsynth_patchfile::save(&patch, Some("Bass"));
        let text = calmsynth_patchfile::to_text(&saved);
        let read = calmsynth_patchfile::from_text(&text).unwrap();
        let loaded = calmsynth_patchfile::load(&read).unwrap();
        assert_eq!(calmsynth_patchfile::save(&loaded, Some("Bass")), saved);
        let config = EngineConfig::at(48_000.0);
        let played = [
            Event { at: 0, played: Played::Pressed { key: 45, velocity: 0.8 } },
            Event { at: 2400, played: Played::Released { key: 45 } },
        ];
        let first = calmsynth_render::render(&patch, config, &[4800], &played).both();
        let again = calmsynth_render::render(&loaded, config, &[4800], &played).both();
        assert!(first.iter().any(|&s| s != 0.0), "it sounds");
        assert!(first.iter().zip(&again).all(|(a, b)| a.to_bits() == b.to_bits()));
    }

    #[test]
    fn a_velocity_add_moves_the_hosts_velocities_within_0_and_1() {
        // 100 and 20 as MIDI counts them is 120.
        let added = with_velocity_added(100.0 / 127.0, 20);
        assert!((added * 127.0 - 120.0).abs() < 1e-4);
        assert_eq!(with_velocity_added(100.0 / 127.0, 0), 100.0 / 127.0);
        assert_eq!(with_velocity_added(100.0 / 127.0, 127), 1.0);
        assert_eq!(with_velocity_added(100.0 / 127.0, -127), 0.0);
        assert_eq!(with_velocity_added(1.0 / 127.0, -1), 0.0);
    }

    #[test]
    fn the_macros_keep_the_ids_nih_plug_gave_them() {
        // clap-validator printed Macro 11 with this ID under NIH-plug, 30 September 2026.
        assert_eq!(macro_id(10), 825_614_060);
        let ids: std::collections::HashSet<u32> = (0..MACROS).map(macro_id).collect();
        assert_eq!(ids.len(), MACROS, "no two macros share an ID");
    }

    #[test]
    fn the_state_is_saved_and_loaded() {
        let patch = calmsynth_patchfile::save(&calmsynth_editing::default_patch(), Some("Lead"));
        let mut macros = vec![0.0; MACROS];
        macros[0] = 0.25;
        macros[1023] = 1.0;
        let slots = vec![SavedSlot { slot: 7, module: "waves1".into(), rest: Some("pitch".into()), setting: None }];
        let (loaded, values, kept) = load_state(&save_state(&patch, &macros, &slots)).unwrap();
        assert_eq!(loaded, Some(patch));
        assert_eq!(values, macros);
        assert_eq!(kept, slots);
    }

    #[test]
    fn a_state_nih_plug_saved_loads() {
        // As NIH-plug saved it: every parameter, each the field's JSON as a string.
        let patch = calmsynth_patchfile::save(&calmsynth_editing::default_patch(), None);
        let json = serde_json::json!({
            "version": "0.1.0",
            "params": { "macro1": { "f32": 0.5 }, "macro2": { "f32": 0.0 }, "macro4": { "f32": 0.75 } },
            "fields": { "patch": serde_json::to_string(&patch).unwrap() },
        });
        let text = serde_json::to_vec(&json).unwrap();
        let mut bytes = (text.len() as u64).to_le_bytes().to_vec();
        bytes.extend(text);
        let (loaded, values, slots) = load_state(&bytes).unwrap();
        assert_eq!(loaded, Some(patch));
        assert_eq!((values[0], values[1], values[3]), (0.5, 0.0, 0.75));
        assert!(slots.is_empty(), "a state from before has no slots");
        assert!(load_state(b"nonsense").is_err());
        assert!(load_state(&[255; 16]).is_err());
    }
}

/// The pitch wheel's two bytes, fine then coarse, as -1 to 1, its middle 8192 at 0 and both ends
/// reached.
fn bend_of(fine: u8, coarse: u8) -> f32 {
    let wheel = i32::from(coarse & 0x7F) << 7 | i32::from(fine & 0x7F);
    let from_middle = wheel - 8192;
    from_middle as f32 / if from_middle > 0 { 8191.0 } else { 8192.0 }
}

#[cfg(test)]
mod midi_tests {
    use super::bend_of;

    #[test]
    fn the_pitch_wheel_reaches_both_ends_and_rests_at_its_middle() {
        assert_eq!(bend_of(0, 0), -1.0);
        assert_eq!(bend_of(0, 64), 0.0);
        assert_eq!(bend_of(127, 127), 1.0);
        assert!((bend_of(0, 96) - 4096.0 / 8191.0).abs() < 1e-7);
    }
}

/// A number for a patch whose notes' random values are seeded by time to begin from: the clock
/// as the plugin starts, with a count of the starts in this process, so that two instances
/// started together part.
fn time_seed() -> u64 {
    static STARTS: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);
    let now =
        std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0, |since| since.as_nanos() as u64);
    let start = STARTS.fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    now ^ start.wrapping_mul(0x9E37_79B9_7F4A_7C15)
}
