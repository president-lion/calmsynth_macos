//! What passes between a CalmSynth plugin and its controller, and how it is framed.
//!
//! PROTOCOL.md, beside this crate, is the specification; this crate is its Rust side, and the
//! controller's C# mirrors it. The fixtures directory holds one sample of every message, which
//! the tests of both sides read and write, so that neither can drift from the other unseen.

#![forbid(unsafe_code)]

use serde::{Deserialize, Serialize};

/// The protocol's version. A controller and a plugin that differ in it say so and go no further.
pub const PROTOCOL: u32 = 66;

/// How a resampled table is brought to full scale.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum ResampleNormalize {
    /// Every frame to its own peak of 1, as Au5 does after resampling.
    EachFrame,
    /// The whole table to a peak of 1 by one gain, the frames' levels kept, as Serum's resampled
    /// tables keep them; so a resample of a resample neither fades nor grows.
    #[default]
    Table,
    /// At the patch's own level, as Serum leaves it.
    Off,
}

/// The longest message either side sends, in bytes; a frame that says it is longer ends the
/// connection. A sample's audio goes in one message, and 256 MiB carries eleven minutes of
/// stereo at 48 kHz in base64.
pub const MOST_FRAME: usize = 256 * 1024 * 1024;

/// The sockets the plugin, the controller and the command line talk over: Windows' own on
/// Windows, the standard library's elsewhere.
pub mod socket {
    #[cfg(unix)]
    pub use std::os::unix::net::{UnixListener, UnixStream};
    #[cfg(windows)]
    pub use uds_windows::{UnixListener, UnixStream};
}

/// CalmSynth's folder in the user's local application data: `%LOCALAPPDATA%\\CalmSynth` on
/// Windows, `~/Library/Application Support/CalmSynth` on the Mac (where .NET's
/// LocalApplicationData puts the controller's), and `$XDG_DATA_HOME/CalmSynth` or
/// `~/.local/share/CalmSynth` elsewhere; nothing where there is no such folder.
pub fn data_folder() -> Option<std::path::PathBuf> {
    let base: std::path::PathBuf = if cfg!(windows) {
        std::env::var_os("LOCALAPPDATA")?.into()
    } else if cfg!(target_os = "macos") {
        std::path::Path::new(&std::env::var_os("HOME")?).join("Library").join("Application Support")
    } else {
        match std::env::var_os("XDG_DATA_HOME") {
            Some(data) if !data.is_empty() => data.into(),
            _ => std::path::Path::new(&std::env::var_os("HOME")?).join(".local").join("share"),
        }
    };
    Some(base.join("CalmSynth"))
}

/// Where the controller listens: `controller.sock` in the data folder (`data_folder`), or
/// nothing where there is no local application data to put it in.
pub fn socket_path() -> Option<std::path::PathBuf> {
    data_folder().map(|folder| folder.join("controller.sock"))
}

/// The player's init patch, what a new instance starts with and `initialize` loads:
/// `%LOCALAPPDATA%\\CalmSynth\\init.calmsynth`, there only once one is set.
pub fn init_patch_path() -> Option<std::path::PathBuf> {
    socket_path().map(|path| path.with_file_name("init.calmsynth"))
}

/// Where the controller listens for clients, such as the command line:
/// `%LOCALAPPDATA%\\CalmSynth\\client.sock`.
pub fn client_socket_path() -> Option<std::path::PathBuf> {
    socket_path().map(|path| path.with_file_name("client.sock"))
}

/// The controller's list of what was last inserted from other patches, newest first, which the
/// command line reads too: `%LOCALAPPDATA%\\CalmSynth\\recent-from-patches.json`, holding
/// `{"recent": [{"path": ..., "modules": [...]}]}`.
pub fn recent_from_patches_path() -> Option<std::path::PathBuf> {
    socket_path().map(|path| path.with_file_name("recent-from-patches.json"))
}

/// Everything a plugin sends.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum FromPlugin {
    Hello(Hello),
    Patch(PatchMessage),
    Reply(Reply),
    Info(Info),
    Reading(Reading),
    Rests(Rests),
    Macros(Macros),
}

/// Macros whose values changed since the last, by the host's hand or the controller's: sent for
/// every macro not at 0 when a controller connects, and then for each one that moves. Not the
/// patch: no new patch is sent and the revision does not move.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Macros {
    pub macros: Vec<MacroValue>,
}

/// Rests the host moved, by automation or its own controls, since the last: the patch is as it
/// was but for these, so no new patch is sent and the revision does not move.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Rests {
    pub rests: Vec<RestMoved>,
}

/// One rest the host moved: the module, the input, and its value now, in the input's units.
#[derive(Clone, Copy, Debug, PartialEq, Serialize, Deserialize)]
pub struct RestMoved {
    pub module: u32,
    pub port: u32,
    pub value: f32,
}

/// What a module told the player, such as a probe's reading, sent as soon as the link has it.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Reading {
    /// The module it is from.
    pub module: u32,
    /// The patch's number for the voice it is about, from 0, or null where the module is global.
    pub voice: Option<u32>,
    /// The sample of the stream it was made at, counted from when the engine began.
    pub time: u64,
    /// What it measured, in the words of the module's setting: "value", "mean", "range",
    /// "peak", "RMS", "note", or "frequency".
    pub reads: String,
    /// What each channel measured: one number, or for a range the lowest and highest. Null is a
    /// number that is infinite or not a number.
    pub left: Vec<Option<f32>>,
    pub right: Vec<Option<f32>>,
}

/// How the instance is running, sent once a second: what the host set it up with, and what it
/// has done since the last.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Info {
    /// The host's name and version, as it gives them: "REAPER 7.42".
    pub host: String,
    /// Samples a second, the largest block the host said it would ask for, and how many samples
    /// late the output is.
    pub sample_rate: f64,
    pub largest_block: u32,
    pub latency: u32,
    /// Whether the host has a thread pool, and how many tasks the voices are split among.
    pub thread_pool: bool,
    pub tasks: u32,
    /// How many notes the patch can sound at once, and how many are sounding.
    pub voices: u32,
    pub sounding: u32,
    /// Bytes the patch's state and scratch take, as its modules declare.
    pub memory: u64,
    /// Blocks processed since the last, and the time they took as a share of the time they
    /// sounded for: the mean, and the worst block's. 1 is all of it.
    pub blocks: u64,
    pub load: f32,
    pub worst_load: f32,
    /// Every macro not at 0, as the host has it now.
    #[serde(default)]
    pub macros: Vec<MacroValue>,
    /// How long sound had been being made when the worst block began, in seconds from the first
    /// of the voices then sounding, and how many were sounding; nothing where none was.
    #[serde(default)]
    pub worst_after: Option<f32>,
    #[serde(default)]
    pub worst_sounding: u32,
    /// The furthest behind the instance fell, in seconds: each block adds the time it took less
    /// the time it sounds for, never going below 0, so a slow block that the quick ones after it
    /// make up costs little, and only lateness that piles up, which a driver's buffers cannot
    /// cover, grows.
    #[serde(default)]
    pub worst_debt: f32,
    /// The loudest sample the host sent on each of the plugin's input ports since the last, the
    /// main input, then the three sidechains, then the track's channels 1 and 2, from 0; empty where
    /// the plugin has none.
    #[serde(default)]
    pub inputs: Vec<f32>,
}

/// A macro's value: its number, from 1, and where it is, from 0 to 1.
#[derive(Clone, Copy, Debug, PartialEq, Serialize, Deserialize)]
pub struct MacroValue {
    pub number: u32,
    pub value: f32,
}

/// A key played by a `play` request: pressed with a velocity from 0 to 1, or released where
/// the velocity is none; `seconds` after the audio thread takes the request up.
#[derive(Clone, Copy, Debug, PartialEq, Serialize, Deserialize)]
pub struct PlayedNote {
    pub seconds: f64,
    /// The key, as MIDI numbers them; left out for the pedal.
    #[serde(default)]
    pub key: u8,
    pub velocity: Option<f32>,
    /// The sustain pedal going down, true, or coming up, false, at that time, in place of a key:
    /// the key and velocity are then not read.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pedal: Option<bool>,
}

/// The first message a plugin sends.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Hello {
    pub protocol: u32,
    /// Which synthesizer, so that a controller can one day hold others: "CalmSynth".
    pub synth: String,
    pub version: String,
    /// This plugin instance, for as long as it lives.
    pub instance: String,
    /// What the host calls it, such as its track's name, where the host says.
    pub name: Option<String>,
    /// The kinds of module that can be inserted, in the order of the player's list: alphabetical
    /// by title, letter case aside.
    pub catalogue: Vec<Kind>,
    /// Every tag a kind in the catalogue has, in alphabetical order, letter case aside.
    #[serde(default)]
    pub tags: Vec<Tag>,
}

/// A kind of module that can be inserted.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Kind {
    /// What a request names it by, and a patch saves: "LFO (Surge XT)".
    pub key: String,
    /// What the player's list calls it: "LFO", with its origin after it where another is called
    /// alike, "chorus (Serum)".
    pub title: String,
    /// The tags the player's list finds it by: what it does, then any more, then where it came
    /// from, "filters", "Surge XT".
    pub tags: Vec<String>,
    /// What it is, for a player who asks.
    pub description: String,
    /// What is said of it after its description, a fact to a line: "Origin: Surge XT",
    /// "Inputs: 1 sound, 7 parameters".
    pub details: Vec<String>,
}

/// A tag kinds are found by in the player's list.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Tag {
    pub name: String,
    /// What it means.
    pub description: String,
    /// Whether the list has it at the top: what a kind does, "filters", rather than what kind of
    /// filter or where it came from.
    pub top: bool,
}

/// The whole patch, sent after the hello and again after every change.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct PatchMessage {
    /// Counts the changes, from 0 when the plugin was made.
    pub revision: u64,
    pub patch: Patch,
    /// The patch has changed since it was last saved to a file, opened, initialized, or loaded
    /// by the host; renaming the instance and its velocity add, which initializing keeps, are
    /// no change.
    #[serde(default)]
    pub unsaved: bool,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Patch {
    /// What the player called the instance, which is saved with its patch; null until they do.
    pub name: Option<String>,
    /// Who made the patch, in full; null where it does not say. Saved with the patch, and taken
    /// from a patch file loaded, where the name is not.
    pub author: Option<String>,
    /// The short tag the author's patch files end with, such as "CC"; null where none is set.
    pub author_tag: Option<String>,
    /// What the patch is, its lines parted by newlines; null where it does not say. Saved with
    /// the patch and taken from a patch file loaded, as the author is; an import's report.
    /// Since version 39.
    #[serde(default)]
    pub description: Option<String>,
    /// What the instance adds to the velocity of every note its host plays, from -127 to 127,
    /// 0 for none, as MIDI counts velocity; the instance's, not the patch's, and not saved.
    pub velocity_add: i32,
    pub modules: Vec<Module>,
    pub connections: Vec<Connection>,
    /// What each metamodule governs, left out where none does. Since version 58.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub governings: Vec<Governing>,
}

/// A metamodule governing a module: from the meta output of the one to the meta input of the
/// other. Its `id` is numbered among the connections', and `remove_connection` and `set_delayed`
/// take it.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Governing {
    pub id: u32,
    /// The metamodule.
    pub from: u32,
    /// The module governed.
    pub to: u32,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub delayed: bool,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Module {
    pub id: u32,
    /// What the player calls it: "VA1".
    pub name: String,
    /// What kind of module: "wavetable oscillator".
    pub kind: String,
    /// What its kind is, for a player who asks.
    pub description: String,
    /// One of the modules every patch has, which is neither removed nor inserted.
    pub core: bool,
    /// A modulation, made and removed with the connections through it.
    pub modulation: bool,
    pub voicing: Voicing,
    /// Whether the voicing is the module's nature and cannot be changed.
    pub voicing_fixed: bool,
    /// Muted by the player: nothing it gives is heard.
    #[serde(default)]
    pub muted: bool,
    /// Soloed by the player: what would be heard beside it is silenced.
    #[serde(default)]
    pub soloed: bool,
    /// Not muted itself, but heard nowhere, all it gives silenced by a solo or a mute elsewhere.
    #[serde(default)]
    pub silenced: bool,
    /// Bypassed by the player: its sound goes straight past it.
    #[serde(default)]
    pub bypassed: bool,
    /// Pinned whole against Randomize.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub pinned: bool,
    /// What it governs where it is a metamodule, "time" for a time multiplier, "oversampling"
    /// for an oversampler, "undersampling" for an undersampler; left out for
    /// every other module. A metamodule has a meta output. Since version 58.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub governs: Option<String>,
    /// Of an autostack, the chain its stack is played as, in words, "filter1 x3 into drive1";
    /// left out for every other module. Since version 64.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub chain: Option<String>,
    /// Whether it makes sound rather than works on it, an oscillator, a kit, or an exciter,
    /// whose inputs for sound are a way back into it: a controller pastes on one beside it.
    /// Left out for every other module. Since version 65.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub makes_sound: bool,
    pub inputs: Vec<Input>,
    pub outputs: Vec<Output>,
    pub settings: Vec<Setting>,
    /// The flow that holds it, by its id, or null for a module of the patch itself
    /// (docs/engine/flows.md).
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub flow: Option<u32>,
    /// What a control shows outside its flow, for a control that a flow holds.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub face: Option<Face>,
}

/// A control as its flow shows it outside: by its label, under its categories, said by its
/// description with every formula in it worked out. Its port outside is its first: the input
/// of one that takes from outside, the output of `out`.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Face {
    pub label: String,
    /// Categories within categories, outermost first; empty for none.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub category: Vec<String>,
    pub kind: FaceKind,
    pub description: String,
    /// A choice's options, in order; its input is the option's number from 1.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub options: Vec<String>,
    /// For `exposed`, the module it shows, by its id, and the part, an input's or a setting's
    /// name, empty for the whole module; the module is left out where the control names none.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub exposes: Option<u32>,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub part: String,
    /// The label of a choice control of the flow that shows this one, or for a section
    /// everything in its category, only while it rests on one of `shown_on`; left out where it
    /// is always shown.
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub shown_by: String,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub shown_on: Vec<String>,
    /// Where its maker chose it for the fitter in the controller: a number's, or an exposed
    /// input's, rest; left out otherwise. Since version 43.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub fit: Option<FaceFit>,
}

/// What the fitter in the controller chooses at first of a flow's control: how sure its maker is
/// of the rest, and the range the fit keeps to, the control's own or the exposed input's.
#[derive(Clone, Copy, Debug, PartialEq, Serialize, Deserialize)]
pub struct FaceFit {
    pub confidence: Confidence,
    pub lowest: f32,
    pub highest: f32,
}

/// How far from a rest the fit's first candidates stray: low, far; high, near.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Confidence {
    Low,
    Middle,
    High,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum FaceKind {
    Number,
    Choice,
    SoundIn,
    Out,
    Exposed,
    /// A choice of wavetables for an oscillator of the flow, `exposes`, its `options` the
    /// tables' names and then "custom".
    Wavetable,
    /// A category of the flow, its `category`: its description, and its condition.
    Section,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Voicing {
    PerVoice,
    Global,
    Follow,
    /// Once for every channel of the notes that feed it: a source of notes, MIDI notes. Since
    /// version 41.
    PerInputNote,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Input {
    pub name: String,
    /// Two channels, or one.
    pub stereo: bool,
    /// For sound, or a parameter.
    pub audio: bool,
    /// What it hears with nothing connected, in its own units.
    pub rest: f32,
    /// Its units, as spoken after a number, such as "semitones"; empty where it is a plain
    /// number.
    pub unit: String,
    /// How far one nudge moves the rest, in its units; 0 where it is not nudged.
    pub nudge: f32,
    /// Whether the module listens to it as it is set now: an oscillator's pitch is not used with
    /// no key tracking, and its frequency is used only then. One not used keeps its rest and its
    /// connections, and is not shown.
    pub used: bool,
    /// What a new connection to it does.
    pub usually: Combines,
    /// What it is, for a player who asks; empty where it is not yet written.
    #[serde(default)]
    pub description: String,
    /// The category the controller's tree shows it under, "operator 3", or empty for none; a
    /// port whose name begins with its category is spoken without it inside the category.
    #[serde(default)]
    pub category: String,
    /// The category it is shown under the other way round, or empty for none: a module whose
    /// ports form a grid, a superfilter's filters by its snapshots, is shown by either, as the
    /// controller chooses. A port without one keeps its category either way. Since version 44.
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub across: String,
    /// Whether Randomize rolls it, outside a flow, and whether it is pinned against that.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub randomized: bool,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub pinned: bool,
    /// What each of its values is called, from 0, where it is a choice rather than a number: a
    /// minimixer's auto gain is "off", "measured", or "static". Left out for a number. Since
    /// version 49.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub options: Vec<String>,
    /// What the controller calls it, where a setting has given it a label its name cannot have,
    /// Twist's harmonics being "detune" in one engine and "bank" in another; left out to be
    /// called by its name, which commands and files still use. Since version 53.
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub label: String,
    /// Whether it takes partials (CalmSynth's docs/engine/partials.md), which join only partials;
    /// two or more into one input are merged. Since version 55.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub partials: bool,
    /// The one kind, by its key in the catalogue, whose module it takes, where there is only
    /// one: "wavetable" for a wavetable oscillator's copy FM, which hears another's copies and
    /// nothing else. An `insert` before it of that kind connects the new module's copies to it
    /// and nothing else of the new module, so a controller inserts it without asking for a
    /// kind. Left out for every other input. Since version 62.
    #[serde(default, skip_serializing_if = "String::is_empty")]
    pub takes: String,
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Output {
    pub name: String,
    pub stereo: bool,
    /// Sound, or a signal for parameters.
    pub audio: bool,
    /// Where its signal usually lies.
    pub lowest: f32,
    pub highest: f32,
    /// What it is, for a player who asks; empty where it is not yet written.
    #[serde(default)]
    pub description: String,
    /// The category the controller's tree shows it under, or empty for none, as an input's.
    #[serde(default)]
    pub category: String,
    /// Whether it gives partials, as an input's. Since version 55.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub partials: bool,
}

/// One of a module's settings, as it stands.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Setting {
    pub name: String,
    pub value: SettingValue,
    /// What it is, for a player who asks; empty where it is not yet written.
    #[serde(default)]
    pub description: String,
    /// The category the controller's tree shows it under, or empty for none, as an input's.
    #[serde(default)]
    pub category: String,
    /// Whether Randomize rolls it, outside a flow, and whether it is pinned against that.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub randomized: bool,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub pinned: bool,
    /// Kept, but not in use as the module's other settings stand, and so not shown: the glide
    /// of a note whose voices do not glide. Since version 40.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub unused: bool,
    /// How far Ctrl+Up and Ctrl+Down move a number setting; none, 0, where they do not. Since
    /// version 40.
    #[serde(default, skip_serializing_if = "is_nothing")]
    pub nudge: f64,
}

fn is_nothing(value: &f64) -> bool {
    *value == 0.0
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum SettingValue {
    /// A number, in the unit named, or none where the unit is empty.
    Number {
        value: f64,
        unit: String,
    },
    Whole {
        value: i64,
        least: i64,
        most: i64,
    },
    Choice {
        chosen: u32,
        options: Vec<String>,
    },
    Switch {
        on: bool,
    },
    /// A wavetable, by the name it was given.
    Table {
        name: String,
    },
    /// A key of the keyboard, as MIDI numbers keys: spoken by its note and octave, 60 as C 4,
    /// and set by [`SettingChange::Whole`].
    Key {
        value: u8,
    },
    /// A sample, by its file's name; whether its audio is missing, for the controller to find
    /// and send with [`Command::SupplySample`]; and where it was found, absolutely and within
    /// the controller's sample folder.
    Sample {
        name: String,
        missing: bool,
        /// Found again, but changed since the patch was saved, by its hash.
        #[serde(default, skip_serializing_if = "std::ops::Not::not")]
        changed: bool,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        absolute: Option<String>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        relative: Option<String>,
    },
    /// A formula, as the player typed it, and what it is a formula of, left out where it is a
    /// curve. Set by [`SettingChange::Formula`].
    Formula {
        text: String,
        #[serde(default, skip_serializing_if = "FormulaAbout::is_curve")]
        about: FormulaAbout,
    },
    /// Words of the player's: a flow's control's label, category, or description. Set by
    /// [`SettingChange::Text`].
    Text {
        text: String,
    },
    /// The code module's code, of several lines, and why it does not compile with the variables
    /// as they now stand, left out where it does. Set by [`SettingChange::Code`].
    Code {
        text: String,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        problem: Option<String>,
        /// Every conversion of units compiling made, by line: "line 2: level, in db, taken as
        /// its gain". Left out where there are none.
        #[serde(default, skip_serializing_if = "Vec::is_empty")]
        conversions: Vec<String>,
    },
}

/// What a formula setting is a formula of, which says what it may name, and so which snippets
/// a controller offers beside its box.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum FormulaAbout {
    /// The curve of an MSEG's segment, of `t` from 0 to 1 along it.
    #[default]
    Curve,
    /// Where a resonator's modes are, of `n`, the mode's number from 1, as multiples of its
    /// pitch.
    ModeRatio,
    /// How strongly each of a resonator's modes sounds, of `n` likewise.
    ModeLevel,
    /// A function module's function of its input, `x`.
    Function,
    /// An autostack's function of the copy, `k`, and the member, `m`, each from 1, and of how
    /// many copies there are, `n`. Since version 60.
    Copies,
}

impl FormulaAbout {
    fn is_curve(&self) -> bool {
        *self == Self::Curve
    }
}

/// A new value for a setting; a wavetable is loaded by [`Command::LoadWavetable`] instead, and
/// a sample by [`Command::LoadSample`] or [`Command::SupplySample`].
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum SettingChange {
    Number {
        value: f64,
    },
    Whole {
        value: i64,
    },
    Choice {
        chosen: u32,
    },
    Switch {
        on: bool,
    },
    /// A formula; one that cannot be read is refused in the words of why.
    Formula {
        text: String,
    },
    /// Words.
    Text {
        text: String,
    },
    /// Code; code that does not compile is refused in the words of why, its line first. With it,
    /// the library files its `#! use` lines name, and those they name, as the sender found them:
    /// the module keeps a copy of each it uses, and of those it uses still that were not sent.
    Code {
        text: String,
        #[serde(default, skip_serializing_if = "Vec::is_empty")]
        library: Vec<CodeFile>,
    },
}

/// A file of functions code may use by `#! use`: its name, as `#! use` names it, and its text.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct CodeFile {
    pub name: String,
    pub text: String,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Combines {
    Adds,
    Multiplies,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct End {
    pub module: u32,
    pub port: u32,
}

/// Where an instance plays its level tone, a sine whose pitch follows how loud its output is
/// (since version 56): nowhere; mixed into its main output, after the limiter; or on its second
/// output port alone, which the host routes where it will.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Tone {
    #[default]
    Off,
    Main,
    Own,
}

/// Which channels of its input a connection arrives at: both, which is not written, or the
/// left or the right alone, of an input with two.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Side {
    #[default]
    Both,
    Left,
    Right,
}

impl Side {
    fn is_both(&self) -> bool {
        *self == Self::Both
    }
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Connection {
    pub id: u32,
    pub from: End,
    pub to: End,
    /// The side of the input that hears it.
    #[serde(default, skip_serializing_if = "Side::is_both")]
    pub side: Side,
    pub delayed: bool,
    pub combines: Combines,
}

/// What became of a request.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Reply {
    /// The request's.
    pub id: u64,
    /// The patch's revision after it; the same as before where it was refused.
    pub revision: u64,
    /// Why it was refused, in words to be spoken, or nothing where it was done.
    pub error: Option<String>,
    /// The module an insert made.
    pub made: Option<u32>,
    /// What a [`Command::ReadTable`] read.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub table: Option<TableReading>,
    /// What is to be said of what was done, a line each: of an insert from a patch, what was
    /// renamed and what was lost.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub said: Vec<String>,
    /// What a [`Command::ReadPatch`] read.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub read: Option<Box<Patch>>,
}

/// A wavetable as an editor shows it: its name, what every frame measures, and, where one was
/// asked for, a frame's harmonics.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct TableReading {
    pub name: String,
    /// Every frame, in order.
    pub frames: Vec<FrameMeasure>,
    /// How many edits of the table can be undone.
    pub undo: u32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub frame: Option<FrameReading>,
    /// How the module reads its frames: as waves, left out; as filter responses, a filter
    /// table's; or as curves, a shaper table's. Since version 45.
    #[serde(default, skip_serializing_if = "TableReads::is_wave")]
    pub reads_as: TableReads,
    /// For responses, the harmonic at the cutoff, where the module's cutoff harmonic rests.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub reference: Option<f32>,
    /// For responses and curves, each frame in words, in order: "low pass, -3 dB at the
    /// cutoff, falls 24 dB an octave".
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub said: Vec<String>,
}

/// How a module reads its table's frames.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum TableReads {
    #[default]
    Wave,
    Response,
    Curve,
}

impl TableReads {
    pub fn is_wave(&self) -> bool {
        *self == TableReads::Wave
    }
}

/// What one frame of a wavetable measures.
#[derive(Clone, Copy, Debug, PartialEq, Serialize, Deserialize)]
pub struct FrameMeasure {
    /// The furthest its wave goes from nothing, and the root of its mean square.
    pub peak: f32,
    pub rms: f32,
    /// How far its wave sits from nothing on the whole.
    pub dc: f32,
    /// The mean of its harmonics' numbers, each counted by its power: 1 for a sine.
    pub brightness: f32,
    /// How many harmonics are within 60 dB of its loudest, and the highest of them.
    pub harmonics: u32,
    pub highest: u32,
    /// The share of its power in odd harmonics, from 0 to 1.
    pub odd: f32,
}

/// One frame's harmonics, the first first, as far as the last that sounds: each one's
/// amplitude, where 1 is a sine of full scale, and its phase in cycles, from 0 up to 1, where 0
/// is a sine and a quarter a cosine.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct FrameReading {
    /// Which frame, from 1.
    pub frame: u32,
    pub amplitudes: Vec<f32>,
    pub phases: Vec<f32>,
    /// For a curve, its output at inputs from -1 to 1 in steps of an eighth, 17 of them. Since
    /// version 45.
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub points: Vec<f32>,
}

/// What a table formula gives: a wave, sample by sample, or the harmonics' amplitudes.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum TableAbout {
    Wave,
    Harmonics,
}

fn default_window() -> u32 {
    4096
}

/// How a recording is cut into a table's frames.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum Slicing {
    /// 2048 samples a frame, harmonic h at h rate / 2048 of the file's rate: anything at all.
    Time,
    /// A period a frame, harmonic h the sound's h-th: a held note.
    Pitch,
    /// Each slice's spectral envelope, the formants without the pitch: speech and singing.
    Envelope,
    /// Each slice's true envelope, resting on the harmonics' peaks, so its level holds at any
    /// pitch: a melody. Since version 47.
    TrueEnvelope,
}

/// A second table for a table formula to read: another module's in the patch, as it is now, or
/// a WAV file's, read as a wavetable oscillator reads one. Since version 50.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "from", rename_all = "snake_case")]
pub enum SecondTable {
    Module { module: u32 },
    File { path: String },
}

/// A change to a wavetable oscillator's table. Frames and harmonics are numbered from 1, as a
/// formula numbers them.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum TableEdit {
    /// Makes frames `first` to `last` from a formula, the table growing where they pass its
    /// end: of a wave, each sample from its `x`; or of harmonics, each one's amplitude, and its
    /// phase from `phase`, or as it was where there is none. `with` is a second table the
    /// formulas may read (`wave2`, `amp2`, `phase2`, `w2`, `a2`, `p2`); since version 50.
    Formula {
        about: TableAbout,
        first: u32,
        last: u32,
        formula: String,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        phase: Option<String>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        with: Option<SecondTable>,
    },
    /// Sets one harmonic of one frame.
    Harmonic { frame: u32, harmonic: u32, amplitude: f64, phase: f64 },
    /// Puts frames `first` to `last` in the order of what `key`, a formula about a frame, gives
    /// for each: the least first, or the greatest where `descending`.
    Sort { first: u32, last: u32, key: String, descending: bool },
    /// A copy of a frame, put after it.
    Duplicate { frame: u32 },
    /// Takes frames away; a table keeps at least one.
    Remove { first: u32, last: u32 },
    /// Moves a frame to another place among the frames.
    Move { from: u32, to: u32 },
    /// Makes the table so many frames, read from the table as it was at as many places evenly
    /// spaced, as an oscillator reads between frames.
    Resize { frames: u32 },
    /// Brings the table's highest peak to 1, or with `each` every frame's own.
    Normalize { each: bool },
    /// Brings frames `first` to `last` toward a slope of `slope` dB an octave, each harmonic
    /// measured against it over `width` octaves about it and moved `amount` of the way, from 0
    /// to 1; each frame keeps its power. Since version 22.
    Flatten { first: u32, last: u32, slope: f64, amount: f64, width: f64 },
    /// Plays the patch as Serum resamples it and makes the table from what it played: one key
    /// held, at a rate where its period is exactly a frame, frame after frame a period each, from
    /// the left channel. `length` is how long that is: in seconds, which chooses the key, the one
    /// whose periods last nearest; or with `tempo_sync`, in minims, the key F0 and the tempo
    /// such that so many minims last as long, so that 2 is Serum's bar. `normalize` brings the
    /// whole table to a peak of 1 by one gain, where it is left out; or each frame to its own; or
    /// leaves it at the patch's level. With a pre-roll, the patch first runs that many seconds in
    /// silence before the key goes down, so that what runs freely, such as a chorus after the
    /// voices, is met where it has got to rather than where it starts. `seed` is the time seed
    /// the patch is played with, from which what draws by time draws (a wavetable's random
    /// phases, the note's random values); where it is left out one is drawn from the clock, so
    /// that each resample draws afresh, as Serum's does. Since version 26; `normalize` a choice
    /// since version 28.
    Resample {
        length: f64,
        #[serde(default)]
        tempo_sync: bool,
        frames: u32,
        velocity: f32,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        pre_roll: Option<f64>,
        #[serde(default)]
        normalize: ResampleNormalize,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        seed: Option<u64>,
    },
    /// Makes the table from a WAV file cut into periods, a frame to each, or `frames` of them
    /// evenly spaced where it has more: its period from `hertz`, or found where there is none.
    Slice {
        path: String,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        hertz: Option<f64>,
        frames: u32,
    },
    /// Makes the table from a WAV file for a filter table or a shaper table, `frames` of it
    /// evenly spaced (since version 46): sliced by time, 2048 samples a frame; by pitch, a period
    /// a frame, its pitch `hertz` or found, as `Slice`; or as spectral envelopes, a filter
    /// table's alone (calmsynth_wavetables::sound::envelopes). A filter table's is brought so
    /// its loudest harmonic is 0 dB, a shaper table's so its highest peak is 1.
    Import {
        path: String,
        slicing: Slicing,
        frames: u32,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        hertz: Option<f64>,
        /// For envelopes, the window each slice is read through, in samples: shorter follows
        /// consonants sooner, longer resolves a low voice's harmonics. 4096 where left out.
        /// Since version 48.
        #[serde(default = "default_window")]
        window: u32,
    },
    /// Calls the table something else; its frames stay as they are. A name of nothing is
    /// refused.
    Rename { name: String },
    /// Puts the table back as it was before the last change to it, on an instance in a host.
    Undo,
}

/// Everything a controller sends.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum FromController {
    Request(Request),
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Request {
    /// Chosen by the controller; the reply carries it back.
    pub id: u64,
    pub command: Command,
}

/// Where an insert puts the new module.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum Place {
    /// Into a connection.
    Between { connection: u32 },
    /// Before an input, taking everything connected to it.
    Before { module: u32, port: u32 },
    /// Before the connections leaving an output, taking the output and connected to where it went.
    Leaving { module: u32, port: u32 },
    /// Beside a module, connected wherever it is.
    Beside { module: u32 },
    /// Connected to nothing.
    Free,
    /// By a meta connection with a module (since version 59): a metamodule made applies to it;
    /// any other module made, where it is a metamodule, is applied to by it. Only `insert`
    /// takes it.
    Meta { module: u32 },
}

/// A control and what it is set to, for [`Command::SetControls`].
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct ControlValue {
    pub module: u32,
    pub value: f32,
}

/// A change to the patch, most of them the controller's gestures.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum Command {
    /// Plain from sound to sound; anything else by way of a new modulation at the input's depth.
    /// To one side of an input with two channels, or to both.
    Connect {
        from: End,
        to: End,
        #[serde(default, skip_serializing_if = "Side::is_both")]
        side: Side,
    },
    /// A modulation between an output and an input, with its minimum and maximum given.
    Modulate {
        from: End,
        to: End,
        #[serde(default, skip_serializing_if = "Side::is_both")]
        side: Side,
        minimum: f32,
        maximum: f32,
    },
    /// Has a metamodule govern a module: its meta output to the other's meta input. Since
    /// version 58.
    Govern {
        from: u32,
        to: u32,
    },
    /// Deletes a connection, and puts back together what it leaves apart; or a governing.
    RemoveConnection {
        connection: u32,
    },
    /// Deletes a module, and puts back together what it leaves apart.
    RemoveModule {
        module: u32,
    },
    /// Swaps two modules' places in the sound: what came into each one's sound in and where its
    /// sound out went go to the other's, and what else each hears or moves stays with it
    /// (since version 52).
    SwapModules {
        a: u32,
        b: u32,
    },
    /// Moves a module to another place in the sound, `place` between or before as an insert's,
    /// closing up where it was as deleting it would (since version 52).
    MoveModule {
        module: u32,
        place: Place,
    },
    /// Moves one end of a connection as the tree shows it, a modulation by its connection to
    /// what it moves: `from`, another output, or `to`, another input, on `side` (since version
    /// 52).
    MoveConnection {
        connection: u32,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        from: Option<End>,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        to: Option<End>,
        #[serde(default, skip_serializing_if = "Side::is_both")]
        side: Side,
    },
    /// Swaps where two connections, as the tree shows them, come from (since version 52).
    SwapConnections {
        a: u32,
        b: u32,
    },
    /// Inserts a module of a kind from the catalogue where `place` says, into `flow` where it is
    /// given, and otherwise into the flow its place is in (docs/engine/flows.md, section 3).
    Insert {
        place: Place,
        module_kind: String,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        flow: Option<u32>,
    },
    /// Writes a flow, with everything within it, to a flow file, and has the flow remember the
    /// file.
    SaveFlow {
        module: u32,
        path: String,
    },
    /// Adds the flow a flow file holds, connected to nothing but the note, the voice sum, and the
    /// output as it was saved, into `flow` where it is given; the reply's `made` is the flow.
    InsertFlow {
        path: String,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        flow: Option<u32>,
        /// Where it is joined, as an insert's place; free where it is left out.
        #[serde(default, skip_serializing_if = "Option::is_none")]
        place: Option<Place>,
        /// A module the flow goes in place of, over `place`: its sound in takes what came into
        /// the module's sound, its out gives where the module's sound went, and the module goes.
        #[serde(default, skip_serializing_if = "Option::is_none")]
        replace: Option<u32>,
    },
    /// Replaces what a flow holds with what its file holds now, keeping its name, where each
    /// control is set, and what is connected to each, by label; `said` says what changed.
    UpdateFlow {
        module: u32,
    },
    /// Makes a new flow holding these modules, which must all be in the same flow or none; the
    /// reply's `made` is the flow.
    MakeFlow {
        modules: Vec<u32>,
    },
    /// Rolls a module (docs/engine/randomize.md). A flow rolls its controls, or one category of
    /// them, `category` its path outermost first, empty for the whole flow: each the maker lets
    /// be randomized and the player has not pinned is moved `amount` of the way, from 0 to 1,
    /// towards a value drawn as its maker says, hidden ones too. Any other module rolls its
    /// inputs, its settings, and the modulations into it, but what is pinned. `seed` draws the
    /// same values again. The roll is heard first and drawn again, up to 12 times, where it is
    /// far louder than the patch was, or silent where the patch was heard and
    /// `may_be_silent` is not set; where none is kept, it is refused and nothing changes.
    Randomize {
        module: u32,
        #[serde(default, skip_serializing_if = "Vec::is_empty")]
        category: Vec<String>,
        amount: f32,
        seed: u64,
        #[serde(default, skip_serializing_if = "std::ops::Not::not")]
        may_be_silent: bool,
    },
    /// Rolls every module of the patch itself as [`Command::Randomize`] rolls one, each flow
    /// by its controls, and every modulation of the patch itself.
    RandomizePatch {
        amount: f32,
        seed: u64,
        #[serde(default, skip_serializing_if = "std::ops::Not::not")]
        may_be_silent: bool,
    },
    /// Sets back what the last randomize moved, of a module or the patch, keeping every edit
    /// since; refused where there is none, or after a patch is loaded.
    UndoRandomize,
    /// Pins a module against Randomize, or one of its inputs or settings, `part` by its name, or
    /// unpins it. A flow's control is pinned by its own setting, "pinned".
    SetPinned {
        module: u32,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        part: Option<String>,
        pinned: bool,
    },
    /// Sets controls of flows where a randomize left them before, each `module` to its `value`:
    /// a number's or a choice's rest, or a wavetable control's table chosen, from 0.
    SetControls {
        values: Vec<ControlValue>,
    },
    /// Takes everything out of a flow into the flow around it, and deletes the flow.
    DissolveFlow {
        module: u32,
    },
    /// Splits a point of an MSEG in two: a new point halfway along its segment, at the level
    /// the curve has there, each half half as long, by the same curve. `point` is the point's
    /// number as its ports name it, from 1; the new point is the next number, and what was
    /// connected to the points after it moves with them. A superfilter's filter is copied
    /// after itself at 0 dB; `across`, its snapshot of that number, a new one halfway to the
    /// next (since version 44).
    SplitPoint {
        module: u32,
        point: u32,
        #[serde(default, skip_serializing_if = "std::ops::Not::not")]
        across: bool,
    },
    /// Fills a polyphonic sequencer with the notes of a MIDI file (.mid), every track and channel
    /// together, from a fixed root of middle C, its loop the whole bars that hold them
    /// (editing/src/clip.rs). The reply's `said` says how many
    /// notes, over how many beats, on how many channels. Since version 42.
    /// What follows an `Import` table edit on a filter or shaper table, from the same file
    /// (since version 46): `line_up`, a filter table's cutoff harmonic set to 1 and its cutoff
    /// to the frequency harmonic 1 was in the file, so every gain falls where it was recorded;
    /// `play_through`, a new MSEG that rises from 0 to 1 over the file's length, once a note,
    /// modulating the position from 0 to 1, so a note plays the file through. `slicing` and
    /// `hertz` as the import had them.
    AfterImport {
        module: u32,
        path: String,
        slicing: Slicing,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        hertz: Option<f64>,
        line_up: bool,
        play_through: bool,
    },
    ImportMidiClip {
        module: u32,
        path: String,
    },
    /// Takes a point of an MSEG out, its length going to the segment before it. What was
    /// connected to it goes with it, and what was connected to the points after it moves with
    /// them. An MSEG keeps two points. A superfilter's filter, or `across` its snapshot, of
    /// that number (since version 44); it keeps one of each.
    RemovePoint {
        module: u32,
        point: u32,
        #[serde(default, skip_serializing_if = "std::ops::Not::not")]
        across: bool,
    },
    Rename {
        module: u32,
        name: String,
    },
    /// Mutes or unmutes a module: what it gives is not played, as if its connections were not
    /// there, and it runs on (docs/engine/graph.md, section 6).
    SetMuted {
        module: u32,
        muted: bool,
    },
    /// Solos or unsolos a module: what would be heard beside it, its sisters, is silenced.
    SetSoloed {
        module: u32,
        soloed: bool,
    },
    /// Unmutes every module.
    ClearMutes,
    /// Unsolos every module.
    ClearSolos,
    /// Bypasses a module or puts it back: its sound goes from its first sound input straight to
    /// where its first sound output went, and it runs on (docs/engine/graph.md, section 6).
    /// Refused for a module without both, and for a core module.
    SetBypassed {
        module: u32,
        bypassed: bool,
    },
    /// Puts back every bypassed module.
    ClearBypasses,
    /// Replaces a module with a new one of a kind from the catalogue, keeping what it can; the
    /// reply's `made` is the new module.
    Replace {
        module: u32,
        module_kind: String,
    },
    /// Copies a module with its settings and connections, each to or from the same module as
    /// the original's, its modulations copied with it; the reply's `made` is the copy.
    Duplicate {
        module: u32,
    },
    /// Names the instance; the name is saved with its patch.
    RenameInstance {
        name: String,
    },
    /// Credits the patch to an author, in full, with the tag their patch files end with; a null
    /// clears either. Saved with the patch.
    SetAuthor {
        author: Option<String>,
        tag: Option<String>,
    },
    /// Describes the patch, its lines parted by newlines; null, or nothing but spaces, clears
    /// it. Saved with the patch. Since version 39.
    SetDescription {
        description: Option<String>,
    },
    /// Writes the patch to a file, in calmsynth-patchfile's format, wavetables and all.
    SavePatch {
        path: String,
    },
    /// Writes a module to a file as it is, with what moves it, as a patch file that says which
    /// module it is (`copied`): to be pasted, or shared; nothing in the patch changes. Since
    /// version 63.
    CopyModule {
        module: u32,
        path: String,
    },
    /// Adds the module of a file `copy_module` wrote, joined where `place` says; what moved it
    /// moves the new one, the same module here where one is alike, and otherwise brought with
    /// it. `remove`, of a module cut from this patch, is deleted once the new one is in, all one
    /// edit. The reply's `made` is the new module, and the first line of its `said` where it
    /// went, "Pasted after", since version 66. Since version 63.
    Paste {
        path: String,
        place: Place,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        remove: Option<u32>,
    },
    /// Replaces the patch with one read from a file. The instance keeps its name.
    LoadPatch {
        path: String,
    },
    /// Replaces the patch with the player's init patch, or with the default patch, a wavetable
    /// sine, where none is set; as `load_patch` does a file's. Where the init patch cannot be
    /// read, the default is loaded and `said` says so.
    Initialize,
    /// Writes the patch to the init patch's file (`init_patch_path`), as `save_patch` does.
    SetInitPatch,
    /// Forgets the init patch, so that the default patch is the init patch again.
    ResetInitPatch,
    /// Reads a patch from a file, playing nothing and changing nothing, for choosing modules of
    /// it to insert: the reply's `read`.
    ReadPatch {
        path: String,
    },
    /// Replaces the patch with one made from a Serum 1 preset (.fxp) by the import
    /// (docs/cli/import.md), as `LoadPatch` does a file's; the import's report, what was stood
    /// in for and what was left out, is the patch's description.
    ImportSerum {
        path: String,
    },
    /// Replaces the patch with one made from a voice of a file of DX7 sysex (.syx) by the import
    /// (docs/cli/import-dx7.md), as `LoadPatch` does a file's: `voice`, from 1, among the file's
    /// voices in order, a bank's 32 or a single voice's one. The import's report is the patch's
    /// description. Since version 38.
    ImportDx7 {
        path: String,
        voice: u32,
    },
    /// Adds modules of a patch in a file, chosen by their names there, with the connections
    /// among them and to the note, the voice sum, and the output, joined where `place` says as
    /// one module inserted there would be, every one that feeds nothing chosen joined there
    /// (docs/controller/dialogs.md, section 4). The reply's `made` is the first added, and
    /// `said` what was renamed and lost.
    InsertFrom {
        path: String,
        modules: Vec<String>,
        place: Place,
    },
    /// As [`Command::InsertFrom`], in place of a module.
    ReplaceFrom {
        path: String,
        modules: Vec<String>,
        module: u32,
    },
    /// Plays the patch away from the host, one key held for so many seconds and let go, until
    /// it is silent, and writes what it played to a WAV file: at the instance's rate, with its
    /// macros where they are. Nothing in the patch changes, and the instance plays on.
    Render {
        key: u8,
        seconds: f64,
        velocity: f32,
        path: String,
    },
    /// Plays a file's patch for the player to hear before it is opened, through this instance's
    /// output beside its own sound: a patch file, a Serum or Surge XT preset, or DX7 sysex (its
    /// `voice`, from 1), told by the file's extension. One key is held and let go, away from the
    /// audio thread, and what it played is mixed into what the instance sends its host, times
    /// `gain`. A preview asked for while another is being made or heard takes its place.
    /// Nothing in the patch changes. A file that cannot be read is heard as nothing, and nothing
    /// is refused.
    Preview {
        path: String,
        #[serde(default = "first_voice")]
        voice: u32,
        key: u8,
        gain: f32,
    },
    /// How loud the preview being heard is, and those after it until one says otherwise.
    SetPreviewGain {
        gain: f32,
    },
    /// Ends the preview being made or heard.
    StopPreview,
    SetRest {
        module: u32,
        port: u32,
        value: f32,
    },
    /// Where the controller keeps wavetables and samples, each a folder or null for none: the
    /// plugin lists the files in them for the host, as a parameter of each wavetable oscillator
    /// and sampler that chooses among them. Nothing in the patch changes.
    SetFolders {
        #[serde(default)]
        wavetables: Option<String>,
        #[serde(default)]
        samples: Option<String>,
        /// Where code's library is: the .ccm files `#! use` names. Code sent with no files has
        /// those it uses read from here, and a .ccm file loaded likewise.
        #[serde(default, skip_serializing_if = "Option::is_none")]
        code: Option<String>,
    },
    /// Reads a .ccm file into a code module: its variables, settings, and code as the file says
    /// (calmsynth_patchfile::ccm), its connections and rests following its variables by name,
    /// and the library files its code uses, as `SettingChange::Code` carries them.
    LoadCode {
        module: u32,
        path: String,
        #[serde(default, skip_serializing_if = "Vec::is_empty")]
        library: Vec<CodeFile>,
    },
    /// Writes a code module to a .ccm file; nothing in the patch changes.
    SaveCode {
        module: u32,
        path: String,
    },
    SetSetting {
        module: u32,
        setting: String,
        value: SettingChange,
    },
    /// Reads a wavetable from a file, as Serum or Surge writes it, into a module's table.
    LoadWavetable {
        module: u32,
        path: String,
    },
    /// Reads a wavetable from a file into one of a module's table settings by its name: a flow's
    /// wavetable control's "table 2".
    LoadTableInto {
        module: u32,
        setting: String,
        path: String,
    },
    /// Changes a wavetable oscillator's table.
    EditTable {
        module: u32,
        edit: TableEdit,
    },
    /// Reads a wavetable oscillator's table, for an editor: what every frame measures, and the
    /// harmonics of `frame`, from 1, where one is named. Nothing in the patch changes; the
    /// reply's `table` is what was read.
    ReadTable {
        module: u32,
        #[serde(default, skip_serializing_if = "Option::is_none")]
        frame: Option<u32>,
    },
    /// Writes a wavetable oscillator's table to a WAV file, as Serum writes one; nothing in the
    /// patch changes.
    SaveTable {
        module: u32,
        path: String,
    },
    /// Reads a sample from a WAV file into a sampler, newly chosen: its root key and loop from
    /// the file, played whole. The command line's way; the controller sends the audio itself.
    LoadSample {
        module: u32,
        path: String,
    },
    /// A sample's audio, decoded by the controller from a file of any format Lightspeed reads,
    /// for a sampler: newly chosen, where `fresh`, its root key and loop from `root` and
    /// `looped` and played whole; or the sample the module already has, found again, its
    /// settings kept. `data` is the channels in turn, each its frames as 32-bit floats,
    /// little-endian, in base64.
    SupplySample {
        module: u32,
        name: String,
        #[serde(default)]
        absolute: Option<String>,
        #[serde(default)]
        relative: Option<String>,
        fresh: bool,
        rate: f64,
        channels: u32,
        data: String,
        #[serde(default)]
        root: Option<u8>,
        /// From the loop's first frame to the frame after its last.
        #[serde(default)]
        looped: Option<(u64, u64)>,
    },
    SetCombines {
        connection: u32,
        combines: Combines,
    },
    SetDelayed {
        connection: u32,
        delayed: bool,
    },
    SetVoicing {
        module: u32,
        voicing: Voicing,
    },
    /// What the instance adds to the velocity of every note its host plays, from -127 to 127;
    /// outside them it is refused. Not an edit to the patch, and refused where there is no
    /// instance.
    SetVelocityAdd {
        add: i32,
    },
    /// Sets macro `number`, from 1, where the host has it, from 0 to 1, as the host's own
    /// control would, and tells the host; a macro whose range is -1 to 1 gives out 2 value - 1.
    /// Not an edit to the patch, and refused where there is no instance.
    SetMacro {
        number: u32,
        value: f32,
    },
    /// The instance's safety (CalmSynth's docs/engine/safety.md), as the controller's safety
    /// dialog sets it: whether the limiter on the final output limits, and where the level tone
    /// plays, if anywhere. The limiter is on and the tone off until this says otherwise, and the
    /// plugin forgets it when it is unloaded. Not an edit to the patch. Since version 56.
    SetSafety {
        limiter: bool,
        #[serde(default)]
        tone: Tone,
    },
    /// Plays keys on the instance, each at its time after the request reaches the audio thread,
    /// as the host's notes are played; changes nothing in the patch.
    Play {
        notes: Vec<PlayedNote>,
    },
    /// Forgets what `play` has yet to play, and releases every key it holds down.
    StopNotes,
}

/// What a client, such as the command line, sends the controller on its own socket.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum FromClient {
    /// First and once.
    ClientHello { protocol: u32 },
    /// A request for one instance, by the name its hello gave it.
    Request { instance: String, id: u64, command: Command },
}

/// What the controller sends a client.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum ToClient {
    /// In answer to the hello: every instance connected.
    Instances { instances: Vec<Connected> },
    /// What became of a request, with the patch after it.
    Reply { instance: String, reply: Reply, patch: PatchMessage },
    /// The hello was refused, or a request named no instance, and why.
    Refused { error: String },
}

/// An instance connected to the controller, as a client sees it.
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct Connected {
    /// The name its hello gave it, which a request names it by.
    pub instance: String,
    /// What the controller calls it: the host's name for it, or "Instance 1" and so on.
    pub name: String,
    pub patch: PatchMessage,
    /// How it was running when it last said, or none before it has.
    pub info: Option<Info>,
}

/// Why a frame could not be read.
#[derive(Debug)]
pub enum FrameError {
    /// It says it is longer than [`MOST_FRAME`].
    TooLong(usize),
    /// Its JSON is not a message.
    Json(serde_json::Error),
}

impl std::fmt::Display for FrameError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::TooLong(length) => write!(f, "a frame of {length} bytes is too long"),
            Self::Json(error) => write!(f, "a frame is not a message: {error}"),
        }
    }
}

impl std::error::Error for FrameError {}

/// A message as a frame: four bytes of its length, little-endian, then its JSON.
pub fn frame(message: &impl Serialize) -> Vec<u8> {
    let json = serde_json::to_vec(message).expect("a message always serialises");
    let mut framed = Vec::with_capacity(4 + json.len());
    framed.extend_from_slice(&(json.len() as u32).to_le_bytes());
    framed.extend_from_slice(&json);
    framed
}

/// Takes bytes as they arrive, in pieces of any size, and gives back whole messages.
#[derive(Debug, Default)]
pub struct Frames {
    buffer: Vec<u8>,
}

impl Frames {
    pub fn new() -> Self {
        Self::default()
    }

    /// Adds bytes as they came.
    pub fn push(&mut self, bytes: &[u8]) {
        self.buffer.extend_from_slice(bytes);
    }

    /// The next whole message, if one has arrived.
    pub fn next<T: for<'a> Deserialize<'a>>(&mut self) -> Option<Result<T, FrameError>> {
        let header: [u8; 4] = self.buffer.get(..4)?.try_into().ok()?;
        let length = u32::from_le_bytes(header) as usize;
        if length > MOST_FRAME {
            return Some(Err(FrameError::TooLong(length)));
        }
        let body = self.buffer.get(4..4 + length)?;
        let message = serde_json::from_slice(body).map_err(FrameError::Json);
        self.buffer.drain(..4 + length);
        Some(message)
    }
}

#[cfg(test)]
mod tests;

/// A file's first voice, where a preview names none.
fn first_voice() -> u32 {
    1
}
