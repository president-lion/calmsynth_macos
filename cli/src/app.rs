//! The command line itself: its words, and what each does.

use crate::{
    analysis, cmaes, compare, fit, fitjob, knob, movement, partials, picture, play, regions, said, session, show,
    sweep, table, tablefit, tap, tutorial,
};

use std::io::Read as _;
use std::path::{Path, PathBuf};
use std::process::ExitCode;

use calmsynth_protocol::{self as protocol, Command, End, Patch, Place, SettingChange, SettingValue};
use clap::{Args, Parser, Subcommand, ValueEnum};
use session::{FileSession, Session};

#[derive(Parser)]
#[command(
    name = "calmsynth",
    version,
    about = "Builds, plays, and measures CalmSynth patches.",
    long_about = "Builds, plays, and measures CalmSynth patches.\n\n\
        Modules, inputs, outputs, and settings are named as `show` names them; a module may \
        also be named by # and its number. Connections are named by the numbers `show` gives \
        them. After an edit, what changed is printed: lines that were, then lines that are now.\n\n\
        A patch is a file, given by --patch, or an instance running in a host, given by --live or \
        --instance and reached through the controller, which must be open."
)]
struct Cli {
    /// The patch file to work on; CALMSYNTH_PATCH if not given.
    #[arg(long, short, global = true, env = "CALMSYNTH_PATCH")]
    patch: Option<PathBuf>,
    /// Works on the instance running in a host, through the controller, where only one is
    /// connected; over --patch and CALMSYNTH_PATCH.
    #[arg(long, short, global = true)]
    live: bool,
    /// Works on this instance, by the controller's name for it or its patch's; over --patch and
    /// CALMSYNTH_PATCH.
    #[arg(long, short, global = true)]
    instance: Option<String>,
    #[command(subcommand)]
    action: Action,
}

/// One line of a batch.
#[derive(Parser)]
#[command(no_binary_name = true)]
pub(crate) struct Line {
    #[command(subcommand)]
    pub(crate) action: Action,
}

#[derive(Subcommand)]
pub(crate) enum CodeArg {
    /// Writes a code module to a .ccm file.
    Save { module: String, file: PathBuf },
    /// Reads a .ccm file into a code module.
    Load { module: String, file: PathBuf },
}

#[derive(Subcommand)]
pub(crate) enum Action {
    /// Makes a new patch file: the default patch, a wavetable sine straight into the voice sum;
    /// not the player's init patch, so that what is built here is built the same everywhere.
    New {
        file: PathBuf,
        /// Writes over a file already there.
        #[arg(long)]
        force: bool,
    },
    /// Lists the instances connected to the controller.
    Instances,
    /// Makes a patch file from a Serum 1 preset (.fxp): its oscillators, noise, sub, filter,
    /// envelopes, LFOs, mod matrix, and effects as CalmSynth's nearest, in Serum's names. The
    /// batch that builds it is kept beside the patch; a report of what was stood in for or left
    /// out is printed and is the patch's description; the macros' values in the preset are said.
    /// From DX7 sysex (.syx), the DX7 flow set to the voice: one voice makes the file `--out`
    /// names, and a bank or several voices a patch for each in the folder it names. From a Surge
    /// XT preset (an .fxp of Surge's), its scenes, effects, and routings on the ports of Surge's
    /// modules (docs/cli/import-surge.md).
    Import {
        preset: PathBuf,
        /// The patch file to make.
        #[arg(short, long)]
        out: PathBuf,
        /// Writes over a file already there.
        #[arg(long)]
        force: bool,
    },
    /// Brings patch files saved by an earlier CalmSynth to the format this one writes. Each is
    /// a file, or a folder, whose .calmsynth files are all brought over. A file as it was is
    /// kept beside it with ".before" after its name, and one in this format already is left
    /// alone. Loading a patch does the same without writing the file.
    Migrate {
        #[arg(required = true)]
        paths: Vec<PathBuf>,
    },
    /// Plays notes or a MIDI file on a live instance, for whoever is listening to the host.
    Play {
        #[command(flatten)]
        playing: Playing,
    },
    /// Releases every key `play` holds on a live instance, and forgets what it has yet to play.
    Stop,
    /// Writes the patch to a file, wavetables and all.
    Save { file: PathBuf },
    /// Replaces the patch with one from a file; the instance keeps its name.
    Load { file: PathBuf },
    /// Prints the patch, or one module and its connections, a line for each thing.
    Show { module: Option<String> },
    /// Lists the kinds of module there are, by the keys `insert` and `replace` take.
    Kinds {
        /// Only the kinds with every one of these tags, such as filters "Surge XT"; with --tags,
        /// the tags among them.
        tags: Vec<String>,
        /// Lists the tags instead, each with how many kinds have it and what it means.
        #[arg(long, conflicts_with_all = ["describe", "json"])]
        list_tags: bool,
        /// Says what each kind is.
        #[arg(long, short)]
        describe: bool,
        /// Prints every kind as JSON, as a new one of it stands: its tags, what it is, and
        /// each input, output, and setting with what it is, for the manual's module pages.
        #[arg(long)]
        json: bool,
    },
    /// Lists what the player last inserted from other patches in the controller, newest first:
    /// each named for its patch and modules, then the file and names as `insert-from` takes them.
    Recent,
    /// Says what a module is, and each of its parts, or one part.
    Describe { module: String, part: Option<String> },
    /// Connects an output to an input. Sound to sound is a plain connection; anything else goes
    /// by way of a new modulation, at the depth the input starts at. A metamodule governs a
    /// module by its meta output to the other's meta input: `connect time1 meta lfo1 meta`.
    Connect {
        from: String,
        output: String,
        to: String,
        input: String,
        /// One side alone of an input that is stereo: its left and right can each be moved by a
        /// modulator of its own.
        #[arg(long)]
        side: Option<SideArg>,
        /// The name for the modulation it makes, where it makes one, in place of the next free
        /// "modN": a name that does not depend on what was made before.
        #[arg(long)]
        name: Option<String>,
    },
    /// Modulates an input from an output, from a minimum to a maximum in the input's units.
    #[command(allow_negative_numbers = true)]
    Modulate {
        from: String,
        output: String,
        to: String,
        input: String,
        minimum: f32,
        maximum: f32,
        /// One side alone of an input that is stereo.
        #[arg(long)]
        side: Option<SideArg>,
        /// The name for the modulation it makes, in place of the next free "modN": a name that
        /// does not depend on what was made before.
        #[arg(long)]
        name: Option<String>,
    },
    /// Sets the minimum and maximum of the modulation a connection goes through. A connection is
    /// named by its number or by its modulation's name, "mod2" or one it was renamed to.
    #[command(allow_negative_numbers = true)]
    Depth { connection: String, minimum: f32, maximum: f32 },
    /// Takes a connection away, by its number, its modulation's name, or "<module> to <module>"
    /// for the plain connection from the one straight to the other; one through a modulation
    /// takes the modulation with it.
    Disconnect { connection: String },
    /// Takes a module away, joining what fed its sound to where its sound went.
    Remove { module: String },
    /// Swaps two modules' places in the sound: what came into each one's sound in and where its
    /// sound out went go to the other's; what moves each, and what its sound moves, stay with it.
    Swap { a: String, b: String },
    /// Moves a module to another place in the sound, `between` a connection or `before` an input
    /// for sound, closing up where it was as removing it would.
    Move {
        module: String,
        #[command(subcommand)]
        place: PlaceArg,
    },
    /// Moves one end of a connection, named as `disconnect` names one: `--from` another module
    /// and output, or `--to` another module and input. A modulation keeps its range where it can.
    Rewire {
        connection: String,
        /// The module and the output, or the input, separated by a comma: "lfo2,out".
        #[arg(long, conflicts_with = "to")]
        from: Option<String>,
        #[arg(long)]
        to: Option<String>,
        #[arg(long)]
        side: Option<SideArg>,
    },
    /// Swaps where two connections, named as `disconnect` names them, come from: each keeps where
    /// it goes, and a modulation its range.
    SwapConnections { a: String, b: String },
    /// Splits a point of an MSEG in two, by its number: a new point halfway along its segment,
    /// which takes the next number. A superfilter's filter is copied after itself at 0 dB.
    SplitPoint {
        module: String,
        point: u32,
        /// A superfilter's snapshot of that number, not its filter: a new one halfway to the next.
        #[arg(long)]
        across: bool,
    },
    /// Takes a point of an MSEG out, by its number; its length goes to the segment before it.
    /// A superfilter's filter, or with --across its snapshot.
    RemovePoint {
        module: String,
        point: u32,
        /// A superfilter's snapshot of that number, not its filter.
        #[arg(long)]
        across: bool,
    },
    /// Makes a module of a kind, somewhere.
    Insert {
        /// The kind, by its key from `kinds`.
        kind: String,
        #[command(subcommand)]
        place: PlaceArg,
        /// The name for the new module, given as it is made, so that a script never depends on
        /// which "WT3" comes next.
        #[arg(long, global = true)]
        name: Option<String>,
        /// The flow the new module goes into, by its name; otherwise the flow its place is in
        /// (docs/engine/flows.md, section 3).
        #[arg(long, global = true)]
        flow: Option<String>,
    },
    /// Makes a new flow holding these modules, comma-separated, all in the same flow or none.
    MakeFlow {
        modules: String,
        /// The new flow's name, in place of the next free "flowN".
        #[arg(long)]
        name: Option<String>,
    },
    /// Takes everything out of a flow into the flow around it, and deletes the flow.
    DissolveFlow { flow: String },
    /// Writes a flow, with everything within it, to a flow file.
    SaveFlow { flow: String, file: PathBuf },
    /// Adds the flow a flow file holds, into the patch or into `--into`, a flow.
    InsertFlow {
        file: PathBuf,
        #[arg(long)]
        into: Option<String>,
        /// Where it is joined, as `insert` places a module; free where it is left out.
        #[command(subcommand)]
        place: Option<PlaceArg>,
        /// A module the flow goes in place of, instead of a place.
        #[arg(long)]
        replace: Option<String>,
        /// The new flow's name, in place of the one it was saved with.
        #[arg(long)]
        name: Option<String>,
    },
    /// Replaces what a flow holds with what its file holds now, each control kept by its label.
    UpdateFlow { flow: String },
    /// Rolls a module, or the whole patch where none is named (docs/engine/randomize.md): a
    /// flow's controls as its maker says, or one category's, "Oscillators, Oscillator 2"; any
    /// other module's inputs, settings, and modulations, but what is pinned.
    Randomize {
        module: Option<String>,
        #[arg(long)]
        category: Option<String>,
        /// How far each moves towards what is drawn, from 0 to 1.
        #[arg(long, default_value_t = 1.0)]
        amount: f32,
        /// Draws the same again; otherwise drawn from the clock.
        #[arg(long)]
        seed: Option<u64>,
        /// Keeps a roll that is silent where the patch was heard.
        #[arg(long)]
        may_be_silent: bool,
    },
    /// Pins a module against Randomize, or one of its inputs or settings by name.
    Pin { module: String, part: Option<String> },
    /// Unpins a module, or one of its inputs or settings by name.
    Unpin { module: String, part: Option<String> },
    /// Adds modules of a patch in a file, by their names there, with the connections among
    /// them and to the note, the voice sum, and the output, joined where the place says; every
    /// one that feeds nothing chosen is joined there. `--replace <module>` puts them in that
    /// module's place instead.
    InsertFrom {
        file: PathBuf,
        /// The modules' names in that patch, comma-separated: "waves1,waves2,filter1".
        modules: String,
        /// The module of this patch they replace, instead of a place.
        #[arg(long)]
        replace: Option<String>,
        #[command(subcommand)]
        place: Option<PlaceArg>,
    },
    /// Puts a module of another kind in a module's place, keeping what can be kept.
    Replace { module: String, kind: String },
    /// Copies a module with its settings and connections, each to or from the same module as
    /// the original's, its modulations copied with it. An effect, a module that works on sound,
    /// is copied before itself instead, so the sound goes through the copy and then the original.
    Duplicate { module: String },
    /// Renames a module.
    Rename { module: String, name: String },
    /// Mutes a module, or with --off unmutes it: nothing it gives is heard, as if its
    /// connections were not there, and it runs on.
    Mute {
        module: String,
        #[arg(long)]
        off: bool,
    },
    /// Solos a module, or with --off unsolos it: what would be heard beside it is silenced. For
    /// a sound, every other sound joining its path to the output; for a modulator, the other
    /// modulations of what it modulates.
    Solo {
        module: String,
        #[arg(long)]
        off: bool,
    },
    /// Bypasses a module, or with --off puts it back: its sound goes straight past it, from its
    /// first sound input to where its first sound output went, and it runs on.
    Bypass {
        module: String,
        #[arg(long)]
        off: bool,
    },
    /// Tidies a patch file, the sound the same: each gain and pan that only trims the module
    /// before or after it is folded into that module's minimixer, what moved it moving the
    /// minimixer in its place, and each at rest is taken out. Says what was done, a line to each
    Tidy,
    /// Unmutes every module.
    UnmuteAll,
    /// Unsolos every module.
    UnsoloAll,
    /// Puts back every bypassed module.
    UnbypassAll,
    /// Names the patch.
    Name { name: String },
    /// Credits the patch to its author, in full, such as "Rory A. Michie (CalmComputers)", and
    /// with --tag the short tag their patch files end with, such as CC. Sets both: either left
    /// out is cleared, so `author` alone credits no one.
    Author {
        author: Option<String>,
        #[arg(long)]
        tag: Option<String>,
    },
    /// Describes the patch, a line to each argument; with none, clears its description.
    Description { lines: Vec<String> },
    /// Sets where an input rests, in its units, or by its option's name where it is a choice, as
    /// a minimixer's auto gain is: off, measured, or static.
    #[command(allow_negative_numbers = true)]
    Set { module: String, input: String, value: String },
    /// Sets a setting: a number, a whole number, an option by its words, on or off, or a
    /// formula.
    #[command(allow_negative_numbers = true)]
    Setting { module: String, setting: String, value: String },
    /// Loads a wavetable into a module from a WAV or .wt file, as Serum or Surge writes them.
    Wavetable { module: String, file: PathBuf },
    /// Reads, makes, and changes a wavetable oscillator's table.
    #[command(long_about = TABLE_HELP)]
    Table {
        #[command(subcommand)]
        what: table::TableArg,
    },
    /// Loads a sample into a sampler from a WAV file, its root key and loop from the file.
    Sample { module: String, file: PathBuf },
    /// Saves a code module to a .ccm file, or loads one into it: its variables, settings, and
    /// code, said at the top in lines beginning #! (docs/files/ccm.md). Loaded, its connections
    /// and rests follow the variables by name, and the files its #! use lines name are read
    /// from the .ccm file's own folder, or else the library folder, CALMSYNTH_CODE_FOLDER.
    Code {
        #[command(subcommand)]
        what: CodeArg,
    },
    /// Fills a polyphonic sequencer with the notes of a MIDI file, every track and channel, from
    /// a fixed root of middle C, its loop the whole bars that hold them; says what it took.
    Clip { module: String, file: PathBuf },
    /// Whether a connection adds or multiplies, by its number or its modulation's name.
    Combines { connection: String, how: CombinesArg },
    /// Whether a connection carries a sample of latency, by its number or its modulation's name.
    Delay { connection: String, delayed: OnOff },
    /// Whether a module plays per voice, for all voices, or as its inputs do.
    Voicing { module: String, voicing: VoicingArg },
    /// Makes the patch poly with so many voices.
    Voices { voices: u32 },
    /// Makes the patch mono.
    Mono { how: MonoArg },
    /// How the patch glides: by time in seconds, or by rate in semitones a second; its halfway,
    /// how far of the way the pitch has gone halfway through, 0 to 1, 0.5 a straight line; or
    /// always on or off, a note after a gap gliding from the last, mono or by smart glide.
    Glide { by: GlideByArg, amount: String },
    /// The most notes held at once, or all.
    Held { held: String },
    /// Seconds a key's release is held back before the patch hears it.
    ReleaseHold { seconds: f64 },
    /// What becomes of the notes before when one begins: ring-out, those let go ringing out
    /// through their release, or fade-out, every note not held fading out in the fade time.
    OldNotes { old_notes: OldNotesArg },
    /// The voices beyond the patch's own, 1 to 32, for notes ringing out and fading; 8 unless
    /// set. A change cuts every note.
    Spares { spares: u32 },
    /// Seconds a note faded out takes, 0.0001 to 0.05; 0.003 unless set.
    FadeTime { seconds: f64 },
    /// Live only: what the instance adds to the velocity of every note its host plays, from
    /// -127 to 127 as MIDI counts velocity, for testing from a keyboard whose velocity cannot be
    /// set. The instance's, not the patch's, and not saved.
    #[command(allow_negative_numbers = true)]
    VelocityAdd { add: i32 },
    /// Smart poly glide, and its chord window in seconds.
    SmartGlide {
        mode: SmartGlideArg,
        #[arg(long)]
        window: Option<f64>,
    },
    /// Carries out commands from a file, or from what is typed in with -, one to a line, # for a
    /// comment; all or none, as the first refused stops the rest and nothing is kept.
    Batch { file: PathBuf },
    /// Guided tutorials (docs/cli/tutorial.md): a factory tutorial's lines and steps, the patch
    /// checked against the tutorial's at a step, what is left to do a line to each thing, and
    /// the tutorial's patch put in its place as a step begins or ends.
    Tutorial {
        #[command(subcommand)]
        what: tutorial::TutorialArg,
    },
    /// Plays the patch offline to a WAV file.
    Render(RenderArgs),
    /// Plays the patch at a WAV file's rate and compares the two: lined up, levelled, and
    /// measured side by side, each difference the patch less the target.
    Compare {
        #[command(flatten)]
        playing: Playing,
        #[command(flatten)]
        args: compare::CompareArgs,
    },
    /// Measures a WAV file, or, given no file, what the patch plays, with --notes or --midi as
    /// render takes them, and says what any taps heard first.
    Analyze {
        file: Option<PathBuf>,
        #[command(flatten)]
        playing: Playing,
        #[command(flatten)]
        options: analysis::Options,
    },
    /// Follows the partials of a WAV file, or of what the patch plays, through time: each one's
    /// frequency, the harmonic it is, its peak, how fast it falls, and its drift; how far the
    /// partials are stretched from harmonics, as a stiff string's inharmonicity; and the noise
    /// beside them.
    Partials {
        file: Option<PathBuf>,
        #[command(flatten)]
        playing: Playing,
        #[command(flatten)]
        options: partials::Options,
    },
    /// The movement within a WAV file, or within what the patch plays, its modulation spectrum:
    /// how the level of each part of the spectrum, the brightness, and the pitch move, how far
    /// and at what rate; and from how fast its harmonics beat, how far apart a unison's copies
    /// are.
    Movement {
        file: Option<PathBuf>,
        #[command(flatten)]
        playing: Playing,
        #[command(flatten)]
        options: movement::Options,
    },
    /// Plays the patch at each of several values of one input, setting, or macro, keeping
    /// nothing, and says how each measure moves: where it rises and falls, where most, and where
    /// less than is heard. Against a target, how far each step is from it, where that is
    /// lowest, and how many dips it has, as the fitter would meet them.
    Sweep(SweepArgs),
    /// Turns the parameters named, each within its range, until the patch is as close as it
    /// comes to one or more targets, each a recording of one note; nothing else is changed. Says
    /// where each parameter went and how much closer each note came, and keeps it with --keep.
    Fit(FitArgs),
    /// Compares a WAV file with another, --against, as compare does a patch: lined up and
    /// levelled, every measure side by side, and where and when the two would be heard to
    /// differ; the file is called "the patch" in what is said.
    Differ {
        file: PathBuf,
        #[command(flatten)]
        args: compare::CompareArgs,
    },
}

const TABLE_HELP: &str = "Reads, makes, and changes a wavetable oscillator's table.\n\n\
    A table is frames, each one cycle of a wave, kept as its harmonics: up to 1024 of them, each \
    an amplitude, where 1 is a sine of full scale, and a phase in cycles, where 0 is a sine and \
    0.25 a cosine. Frames and harmonics are numbered from 1.\n\n\
    A formula is arithmetic: numbers, + - * / % ^, brackets, comparisons (< > <= >= == !=, each 1 \
    or 0), and, or, not, and the functions sin cos tan asin acos atan atan2 sinh cosh tanh (in \
    radians), exp ln log2 log10 sqrt pow, abs sign floor ceil round frac mod, min max clamp lerp, \
    if(test, then, otherwise), and db(decibels). It may name pi, tau, e, and rand, a number drawn \
    afresh from -1 to 1; frame, the frame's number; frames, how many there are; z, from 0 at the \
    first frame being made to 1 at the last; and amp(h) and phase(h), any harmonic as it is, or \
    amp(h, frame) in another frame.\n\n\
    A wave formula also has x, the sample's place in the cycle from 0 up to 1; w, the wave as it \
    is there; and wave(x), or wave(x, frame), the wave anywhere else. A harmonics formula has h, \
    the harmonic's number; a, its amplitude as it is; and p, its phase. A sort's formula has \
    peak, rms, crest, brightness, harmonics, highest, dc, and odd.\n\n\
    With --with, a wave or harmonics formula reads a second table, another module's or a WAV \
    file's: wave2(x), amp2(h), and phase2(h), and w2, a2, and p2, as wave, amp, phase, w, a, and \
    p read this one. Its frame is the one as far through its frames as this one is through those \
    being made, or amp2(h, frame).\n\n\
    Examples: `table wave osc \"sin(tau * x)\"` a sine; `table harmonics osc \"1 / h\"` a saw; \
    `table harmonics osc \"if(h % 2 == 1, 1 / h, 0)\"` a square; `table harmonics osc \"amp(h - \
    3)\" --phase \"phase(h - 3)\"` every harmonic three places up; `table harmonics osc \"a\" \
    --phase \"rand\"` the same harmonics at random phases; `table harmonics osc \"1 / h ^ (1 + \
    z)\" --frames 1-64` a saw that dulls across 64 frames; `table harmonics osc \"if(a2 > 0.001, \
    a, 0)\" --with osc2` only the harmonics osc2's table has; `table sort osc brightness`.";

#[derive(Subcommand)]
pub(crate) enum PlaceArg {
    /// Into a connection, by its number.
    Between { connection: u32 },
    /// Before an input: into the sound, or modulating a parameter.
    Before { module: String, input: String },
    /// Before the connections leaving an output, taking them over.
    Leaving { module: String, output: String },
    /// Beside a module, getting every connection out of it too.
    Beside { module: String },
    /// Connected to nothing.
    Free,
    /// By a meta connection with a module: a metamodule made applies to it, and any other
    /// module made is applied to by it, where it is a metamodule.
    Meta { module: String },
}

#[derive(Clone, Copy, ValueEnum)]
pub(crate) enum SideArg {
    Left,
    Right,
}

fn side(side: Option<SideArg>) -> protocol::Side {
    match side {
        None => protocol::Side::Both,
        Some(SideArg::Left) => protocol::Side::Left,
        Some(SideArg::Right) => protocol::Side::Right,
    }
}

#[derive(Clone, Copy, ValueEnum)]
pub(crate) enum CombinesArg {
    Adds,
    Multiplies,
}

#[derive(Clone, Copy, ValueEnum)]
pub(crate) enum OnOff {
    On,
    Off,
}

#[derive(Clone, Copy, ValueEnum)]
pub(crate) enum VoicingArg {
    PerVoice,
    Global,
    Follow,
}

#[derive(Clone, Copy, ValueEnum)]
pub(crate) enum MonoArg {
    Glide,
    Retrigger,
}

#[derive(Clone, Copy, ValueEnum)]
pub(crate) enum GlideByArg {
    Time,
    Rate,
    Halfway,
    Always,
}

#[derive(Clone, Copy, ValueEnum)]
pub(crate) enum OldNotesArg {
    RingOut,
    FadeOut,
}

#[derive(Clone, Copy, ValueEnum)]
pub(crate) enum SmartGlideArg {
    Off,
    Retarget,
    Nearest,
    /// Each note a voice of its own, setting out from the note struck last.
    FromLast,
}

#[derive(Args)]
pub(crate) struct RenderArgs {
    /// Where the WAV file goes.
    #[arg(long, short)]
    out: PathBuf,
    /// Writes a spectrogram of the rendering to this PNG file too, as analyze --png does.
    #[arg(long)]
    png: Option<PathBuf>,
    /// Draws it on a linear frequency axis, as analyze --linear does.
    #[arg(long, requires = "png")]
    linear: bool,
    /// Whether it is sharp in time or in frequency, as analyze --resolution takes it.
    #[arg(long, value_enum, default_value_t)]
    resolution: picture::Resolution,
    #[command(flatten)]
    playing: Playing,
}

#[derive(Args)]
pub(crate) struct SweepArgs {
    /// The module, or "macro" to sweep a macro.
    module: String,
    /// The input, as its rest; or a setting; or for a macro, its number from 1.
    what: String,
    /// From..to, as 200..8000, or values joined by commas, as 1,2,4; for a choice or a switch,
    /// nothing goes through every option.
    #[arg(allow_hyphen_values = true)]
    values: Option<String>,
    /// How many values from..to is played at.
    #[arg(long, default_value_t = 9)]
    steps: usize,
    /// How the values are spread: by ratio for hertz and seconds, evenly otherwise, unless said.
    #[arg(long, value_enum)]
    spacing: Option<SpacingArg>,
    /// What is measured at each step, joined by commas: loudness, peak, pitch, brightness,
    /// rolloff, flatness, attack, length, decay, width, harmonic2 to harmonic32, and against a
    /// target, heard and distance. By default loudness, pitch, and brightness, and heard first
    /// against a target.
    #[arg(long, value_delimiter = ',')]
    measure: Vec<String>,
    /// A WAV file to measure each step against, lined up and levelled as compare does; played
    /// at its rate.
    #[arg(long, short)]
    against: Option<PathBuf>,
    /// Prints the steps as JSON.
    #[arg(long)]
    json: bool,
    #[command(flatten)]
    playing: Playing,
}

#[derive(Args)]
pub(crate) struct FitArgs {
    /// A parameter the fitter may turn and the range it keeps to: a module, its input (its
    /// rest) or a setting that is a number, and from..to; "ladder1 cutoff 200..8000", "macro 3
    /// 0..1". Searched in octaves for hertz and seconds. May be given again.
    /// Reads the whole fit from a JSON file and says what it does a line of JSON at a time,
    /// keeping nothing, as the controller runs it; `stop` on the input stops it.
    #[arg(long, conflicts_with_all = ["params", "targets", "table", "choices"])]
    setup: Option<PathBuf>,
    #[arg(long = "param")]
    params: Vec<String>,
    /// A setting of options the fitter chooses among: a module and its setting, every option,
    /// or after = the options joined by commas: "distortion1 shape", "filter1 kind=low pass,band
    /// pass". Each combination of the choices is fitted briefly, from the same start, and the
    /// best fitted in full. May be given again; at most 64 combinations.
    #[arg(long = "choice")]
    choices: Vec<String>,
    /// The evaluations each combination of choices is given before the best is fitted in full;
    /// by default a quarter of the budget.
    #[arg(long)]
    choice_budget: Option<usize>,
    /// A wavetable oscillator whose table is fitted too: solved for each candidate, not
    /// searched, a few frames sharing the target's phases, the curve through them the patch's
    /// own frame input and what modulates it.
    #[arg(long)]
    table: Option<String>,
    /// How many frames the fitted table has: few, so that it cannot copy the recording.
    #[arg(long, default_value_t = 8)]
    table_frames: usize,
    /// How much neighbouring frames are held alike, against the targets: 0 for not at all.
    #[arg(long, default_value_t = 0.1)]
    table_smooth: f64,
    /// Lets the fitted table's frames differ in level, where otherwise each is brought to one
    /// power and the loudness over time is left to the patch.
    #[arg(long)]
    table_levels: bool,
    /// Solves the table from only so many seconds of each target, from its start: before an
    /// effect that smears time, such as a reverb, dominates, as the solve takes each moment's
    /// sound to come from the table at that moment. Fit the reverb after, the table kept.
    #[arg(long)]
    table_until: Option<f64>,
    /// The most harmonics the fitted table has.
    #[arg(long, default_value_t = 256)]
    table_harmonics: usize,
    /// A note and the recording of it to fit to, joined by =, the note written as --notes
    /// writes a step: "C3=target.wav", "C2:2=low.wav" to hold it 2 seconds. May be given again,
    /// such as a low note and a high one for a patch played over the keyboard.
    #[arg(long = "target")]
    targets: Vec<String>,
    /// Seconds each note is held where its step does not say.
    #[arg(long, default_value_t = 1.0)]
    length: f64,
    /// Velocity of the notes, from 0 to 1.
    #[arg(long, default_value_t = 0.8)]
    velocity: f32,
    /// A macro set from the start, numbered from 1, as its module gives it out: --macro 3=0.5,
    /// or --macro 3=-1 for one whose range is -1 to 1, which is at 0 unless given. May be given
    /// again.
    #[arg(long = "macro", value_parser = parse_macro)]
    macros: Vec<(usize, f32)>,
    /// The most evaluations, each one candidate played at every note; by default 100 and 150
    /// for each parameter.
    #[arg(long)]
    budget: Option<usize>,
    /// Candidates a generation; by default 4 and 3 times the natural log of the number of
    /// parameters. More are slower and surer where the distance is rough.
    #[arg(long)]
    population: Option<usize>,
    /// How far the first candidates stray from the start, as a share of each range.
    #[arg(long, default_value_t = 0.25)]
    spread: f64,
    /// The seed the candidates are drawn by: one seed fits the same on every machine.
    #[arg(long, default_value_t = 1)]
    seed: u64,
    /// Fits the worst note rather than the notes' mean.
    #[arg(long)]
    worst: bool,
    /// Leaves each rendering where it is in time, where otherwise it is moved to begin where its
    /// target does.
    #[arg(long)]
    no_align: bool,
    /// Leaves each rendering as loud as it is, where otherwise it is brought to its target's
    /// loudness; for fitting a level.
    #[arg(long)]
    no_level: bool,
    /// Keeps what was found in the patch.
    #[arg(long)]
    keep: bool,
}

#[derive(Clone, Copy, ValueEnum)]
enum SpacingArg {
    Even,
    Ratio,
}

/// What is played, and how.
#[derive(Args, Clone)]
pub struct Playing {
    /// Notes, step after step: a chord's keys joined by +, _ for a rest, :seconds after a
    /// step to hold it longer or shorter than --length, and * after a step for the sustain
    /// pedal, down from the first marked step until the step after the last of a run of them.
    /// "C3+E3+G3 F3+A3+C4:2 _ G2", "C3* E3* G3* C4".
    #[arg(long, short, conflicts_with = "midi")]
    notes: Option<String>,
    /// A MIDI file to play instead.
    #[arg(long, short)]
    midi: Option<PathBuf>,
    /// Seconds each step is held.
    #[arg(long, default_value_t = 1.0)]
    length: f64,
    /// Seconds of nothing between steps.
    #[arg(long, default_value_t = 0.0)]
    gap: f64,
    /// Velocity of written notes, from 0 to 1.
    #[arg(long, default_value_t = 0.8)]
    velocity: f32,
    /// Seconds after the last release; by default, until half a second of silence, at most
    /// 30 seconds.
    #[arg(long)]
    tail: Option<f64>,
    /// Samples a second: by default a live instance's, or 48000; compare plays at the target's.
    #[arg(long)]
    rate: Option<u32>,
    /// A macro set from the start, numbered from 1, as its module gives it out: --macro 3=0.5,
    /// or --macro 3=-1 for one whose range is -1 to 1, which is at 0 unless given. May be given
    /// again.
    #[arg(long = "macro", value_parser = parse_macro)]
    macros: Vec<(usize, f32)>,
    /// The host's tempo, in beats a minute, which modules with tempo sync on follow; 120 if
    /// not given, at which they play as they would unsynced.
    #[arg(long)]
    tempo: Option<f32>,
    /// Where the notes' random values begin for a patch whose note seeds them by time, as a new
    /// instance draws from the clock: 0 if not given, so that a rendering is the same every time.
    /// A patch with a fixed seed keeps its own.
    #[arg(long)]
    seed: Option<u64>,
    /// Renders without the safety limiter on the final output, so that a patch over full scale
    /// is heard as it is, for measuring against a synth that does not limit (Surge's renders);
    /// the file may then go over full scale. Never for listening at volume.
    #[arg(long = "no-limiter")]
    no_limiter: bool,
    /// Listens to a module's input, as the module hears it after every connection, or its
    /// output, and says what it did, note by note for a module per voice: a module and the
    /// port, with "in" or "out" after where both have the name, the output otherwise. "filter1
    /// cutoff", "lfo1 out", "voice sum audio in". May be given again.
    #[arg(long = "tap")]
    taps: Vec<String>,
    /// Writes what each tap heard to a WAV file in this folder, its numbers as they are, for
    /// analyze to read.
    #[arg(long, requires = "taps")]
    tap_wav: Option<PathBuf>,
    /// A WAV file the host sends in, for the patch's host inputs: its channels in order onto the
    /// main input's left and right, then sidechain 1's, 2's, and 3's; a mono file onto both of
    /// the main input's. Played from the start at its own rate, which the rendering takes unless
    /// --rate says otherwise, when the two must agree. With no notes, the patch plays it alone.
    #[arg(long)]
    input: Option<PathBuf>,
}

fn parse_macro(text: &str) -> Result<(usize, f32), String> {
    let (number, value) = text.split_once('=').ok_or("a macro is its number, =, and a value in its range")?;
    Ok((
        number.trim().parse().map_err(|_| "a macro's number is a whole number")?,
        value.trim().parse().map_err(|_| "a macro's value is a number")?,
    ))
}

impl Playing {
    fn played(&self) -> Result<Vec<play::Timed>, String> {
        let mut played = match (&self.notes, &self.midi) {
            (Some(notes), None) => play::notes(notes, self.length, self.gap, self.velocity),
            (None, Some(midi)) => play::midi(midi),
            (None, None) if self.input.is_some() => Ok(Vec::new()),
            _ => Err("say what to play, with --notes, --midi, or --input".into()),
        }?;
        if let Some(bpm) = self.tempo {
            if calmsynth_engine::pace_of(bpm).is_none() {
                return Err("a tempo is a number of beats a minute above 0".into());
            }
            played.insert(0, play::Timed { seconds: 0.0, played: calmsynth_engine::Played::Tempo { bpm } });
        }
        Ok(played)
    }

    fn tail(&self) -> play::Tail {
        self.tail.map_or(play::Tail::UntilSilent { most: 30.0 }, play::Tail::Seconds)
    }

    /// Plays the patch offline, with the macros a live instance has, and any given over them,
    /// and says what the taps heard.
    fn render(&self, session: &mut dyn Session, rate: u32) -> Result<play::Rendered, String> {
        let (rendered, taps) = self.render_tapped(session, rate)?;
        for line in said::lines(&taps) {
            println!("{line}");
        }
        Ok(rendered)
    }

    /// Refuses what is to be played where a file is measured instead.
    fn nothing_to_play(&self, command: &str) -> Result<(), String> {
        if self.notes.is_some() || self.midi.is_some() || self.input.is_some() || !self.taps.is_empty() {
            return Err(format!(
                "{command} measures the file given, or plays the patch with --notes or --midi; not both"
            ));
        }
        Ok(())
    }

    /// Plays the patch offline, as `render`, giving what the taps heard as a tree to be said
    /// with what follows.
    fn render_tapped(&self, session: &mut dyn Session, rate: u32) -> Result<(play::Rendered, Vec<said::Said>), String> {
        let (document, patch) = session.copy()?;
        let taps = self
            .taps
            .iter()
            .map(|text| {
                let mut tap = tap::parse(&patch, text)?;
                tap::in_units_heard(&mut tap, &document);
                Ok(tap)
            })
            .collect::<Result<Vec<_>, String>>()?;
        let tapped: Vec<_> = taps.iter().map(|tap| tap.tapped).collect();
        let mut macros = session.macros();
        macros.retain(|(number, _)| !self.macros.iter().any(|(given, _)| given == number));
        macros.extend_from_slice(&self.macros);
        calmsynth_render::notes::set_time_seed(self.seed.unwrap_or(0));
        calmsynth_render::notes::set_no_limiter(self.no_limiter);
        let input = match &self.input {
            Some(path) => {
                let (input_rate, channels) = play::input(path)?;
                if input_rate != rate {
                    return Err(format!(
                        "{} is at {input_rate} Hz and the rendering at {rate} Hz; give --rate {input_rate}",
                        path.display()
                    ));
                }
                channels
            }
            None => Vec::new(),
        };
        let rendered =
            play::render_with_input(&document, rate, &self.played()?, &macros, self.tail(), &tapped, &input)?;
        let heard = tap::said(&taps, &rendered.traces, rendered.rate);
        if let Some(folder) = &self.tap_wav {
            tap::write(folder, &taps, &rendered.traces, rendered.rate)?;
        }
        Ok((rendered, heard))
    }

    /// Plays the patch for a measure of the sound: the sound, and what is said before the
    /// measure, the taps and then how long it played.
    fn sound(&self, session: &mut dyn Session) -> Result<(analysis::Sound, Vec<said::Said>), String> {
        let rate = self.rate(session);
        let (rendered, mut before) = self.render_tapped(session, rate)?;
        before.push(said::Said::leaf(format!(
            "played: {:.2} seconds at {} Hz",
            rendered.left.len() as f64 / f64::from(rendered.rate),
            rendered.rate
        )));
        let sound = analysis::Sound { rate: rendered.rate, left: rendered.left, right: rendered.right };
        Ok((sound, before))
    }

    fn rate(&self, session: &dyn Session) -> u32 {
        let input_rate = self
            .input
            .as_deref()
            .and_then(|path| hound::WavReader::open(path).ok())
            .map(|reader| reader.spec().sample_rate);
        self.rate.or(input_rate).or(session.rate()).unwrap_or(48_000)
    }
}

/// One of the controller's recent inserts from a patch.
#[derive(serde::Deserialize)]
struct RecentGraft {
    path: PathBuf,
    modules: Vec<String>,
}

#[derive(serde::Deserialize)]
struct RecentDocument {
    recent: Vec<RecentGraft>,
}

fn recent() -> Result<(), String> {
    let path = protocol::recent_from_patches_path().ok_or("there is no local application data")?;
    let recent = match std::fs::read(&path) {
        Ok(json) => {
            serde_json::from_slice::<RecentDocument>(&json)
                .map_err(|error| format!("{} cannot be read: {error}", path.display()))?
                .recent
        }
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Vec::new(),
        Err(error) => return Err(format!("{} cannot be read: {error}", path.display())),
    };
    if recent.is_empty() {
        println!("Nothing has been inserted from a patch yet.");
    }
    for graft in recent {
        let patch = graft.path.file_stem().unwrap_or_default().to_string_lossy();
        let gone = if graft.path.exists() { "" } else { " (the file is gone)" };
        println!(
            "{patch} {}: \"{}\" \"{}\"{gone}",
            graft.modules.join(", "),
            graft.path.display(),
            graft.modules.join(",")
        );
    }
    Ok(())
}

pub fn main() -> ExitCode {
    let cli = Cli::parse();
    match run(cli) {
        Ok(()) => ExitCode::SUCCESS,
        Err(error) => {
            eprintln!("{error}");
            ExitCode::FAILURE
        }
    }
}

fn run(cli: Cli) -> Result<(), String> {
    match cli.action {
        Action::New { file, force } => {
            if file.exists() && !force {
                return Err(format!("{} is there already; --force writes over it", file.display()));
            }
            let mut session = FileSession::new(&file, calmsynth_editing::default_patch());
            session.finish()?;
            println!("Made {}.", file.display());
            for line in show::lines(&session.patch(), None) {
                println!("{line}");
            }
            Ok(())
        }
        Action::Import { preset, out, force } => {
            if preset.extension().is_some_and(|e| e.eq_ignore_ascii_case("syx")) {
                import_dx7(&preset, &out, force)
            } else if is_surge_preset(&preset) {
                import_surge(&preset, &out, force)
            } else {
                import_serum(&preset, &out, force)
            }
        }
        Action::Kinds { tags, list_tags, describe, json } => {
            if json {
                return kinds_json(&tags);
            }
            if list_tags {
                kind_tags(&tags);
            } else {
                kinds(&tags, describe);
            }
            Ok(())
        }
        Action::Recent => recent(),
        Action::Analyze { file: Some(file), playing, options } => {
            playing.nothing_to_play("analyze")?;
            analysis::analyze_file(&file, &options)
        }
        Action::Partials { file: Some(file), playing, options } => {
            playing.nothing_to_play("partials")?;
            partials::partials_file(&file, &options)
        }
        Action::Movement { file: Some(file), playing, options } => {
            playing.nothing_to_play("movement")?;
            movement::movement_file(&file, &options)
        }
        Action::Differ { file, args } => {
            let first = analysis::Sound::read(&file)?;
            let target = analysis::Sound::read(&args.against)?;
            if first.rate != target.rate {
                return Err(format!(
                    "{} is at {} Hz and {} at {} Hz; differ compares files of one rate",
                    file.display(),
                    first.rate,
                    args.against.display(),
                    target.rate
                ));
            }
            compared(&first, &target, &args, Vec::new())
        }
        Action::Table { what: table::TableArg::History { module: None, file: Some(file), frames, against, json } } => {
            table::history(None, None, Some(&file), frames.as_deref(), against.as_deref(), json)
        }
        Action::Migrate { paths } => migrate(&paths),
        Action::Tutorial { what } if !what.on_patch() => tutorial::run(what),
        Action::Instances => {
            let (_, _, instances) = session::LiveSession::instances()?;
            if instances.is_empty() {
                println!("No instance is connected.");
            }
            for connected in instances {
                let mut line = format!("instance \"{}\"", connected.name);
                if let Some(name) = &connected.patch.patch.name {
                    line += &format!(", patch \"{name}\"");
                }
                if let Some(info) = &connected.info {
                    line += &format!(
                        ", {} Hz, {} of {} voices sounding, in {}",
                        info.sample_rate, info.sounding, info.voices, info.host
                    );
                    if !info.macros.is_empty() {
                        let macros: Vec<_> =
                            info.macros.iter().map(|m| format!("{} at {}", m.number, m.value)).collect();
                        line += &format!(", macros {}", macros.join(", "));
                    }
                }
                println!("{line}");
            }
            Ok(())
        }
        action if cli.live || cli.instance.is_some() => {
            let mut session = session::LiveSession::connect(cli.instance.as_deref())?;
            on_session(&mut session, action)
        }
        Action::Play { .. } | Action::Stop => {
            Err("keys are played on a live instance, with --live or --instance; render a file instead".into())
        }
        action => {
            let path = cli.patch.ok_or("say which patch file, with --patch or CALMSYNTH_PATCH")?;
            let mut session = FileSession::open(&path)?;
            on_session(&mut session, action)
        }
    }
}

/// What is done to a patch, wherever it is.
fn on_session(session: &mut dyn Session, action: Action) -> Result<(), String> {
    match action {
        Action::Show { module } => {
            let patch = session.patch();
            let only = module.map(|name| show::find_module(&patch, &name).map(|m| m.id)).transpose()?;
            for line in show::lines(&patch, only) {
                println!("{line}");
            }
            Ok(())
        }
        Action::Describe { module, part } => describe(&session.patch(), &module, part.as_deref()),
        Action::Table { what: table::TableArg::Show { module, frame, harmonics, hertz } } => {
            table::show(session, &module, frame, harmonics.as_deref(), hertz)
        }
        Action::Table { what: table::TableArg::Save { module, file } } => table::save(session, &module, &file),
        Action::Code { what: CodeArg::Save { module, file } } => {
            let id = show::find_module(&session.patch(), &module)?.id;
            session.apply(Command::SaveCode { module: id, path: absolute(&file) })?;
            println!("Saved {}.", file.display());
            Ok(())
        }
        Action::Code { what: CodeArg::Load { module, file } } => {
            let id = show::find_module(&session.patch(), &module)?.id;
            let text = std::fs::read_to_string(&file)
                .map_err(|error| format!("could not read {}: {error}", file.display()))?;
            let ccm = calmsynth_patchfile::ccm::parse(&text)?;
            let beside = std::fs::canonicalize(&file).ok().and_then(|f| f.parent().map(std::path::Path::to_path_buf));
            let library_folder = code_folder();
            let folders: Vec<&std::path::Path> =
                beside.iter().chain(library_folder.iter()).map(std::path::PathBuf::as_path).collect();
            let library = calmsynth_patchfile::read_library(&format!("{}\n{}", ccm.code, ccm.spectrum), &folders)
                .into_iter()
                .map(|(name, text)| calmsynth_protocol::CodeFile { name, text })
                .collect();
            let before = show::lines(&session.patch(), None);
            let (_, said) = session.apply_saying(Command::LoadCode { module: id, path: absolute(&file), library })?;
            session.finish()?;
            print_changes(&before, &show::lines(&session.patch(), None), true);
            for line in said {
                println!("{line}");
            }
            Ok(())
        }
        Action::Table { what: table::TableArg::History { module, file, frames, against, json } } => table::history(
            Some(session),
            module.as_deref(),
            file.as_deref(),
            frames.as_deref(),
            against.as_deref(),
            json,
        ),
        // A table's change says the table after it, as the patch's lines do not show it.
        Action::Table { what } => {
            table::edit(session, what)?;
            session.finish()
        }
        Action::Render(args) => {
            let rate = args.playing.rate(session);
            let rendered = args.playing.render(session, rate)?;
            calmsynth_render::wav::write(&args.out, rendered.rate, &rendered.left, &rendered.right)
                .map_err(|error| format!("could not write {}: {error}", args.out.display()))?;
            println!(
                "Wrote {}: {:.2} seconds at {} Hz.",
                args.out.display(),
                rendered.left.len() as f64 / f64::from(rendered.rate),
                rendered.rate
            );
            analysis::summary(&rendered, &session.patch());
            if let Some(png) = &args.png {
                let sound = analysis::Sound { rate: rendered.rate, left: rendered.left, right: rendered.right };
                picture::spectrogram(&sound, png, picture::view(args.linear, args.resolution))?;
                println!("spectrogram: {}", png.display());
            }
            Ok(())
        }
        Action::Sweep(args) => sweep(session, args),
        Action::Tutorial { what } => tutorial::on_session(session, what),
        Action::Fit(args) => fit_command(session, args),
        Action::Compare { playing, args } => {
            let target = analysis::Sound::read(&args.against)?;
            let (rendered, taps) = playing.render_tapped(session, target.rate)?;
            let patch = analysis::Sound { rate: rendered.rate, left: rendered.left, right: rendered.right };
            compared(&patch, &target, &args, taps)
        }
        Action::Analyze { file: None, playing, options } => {
            let (sound, before) = playing.sound(session)?;
            analysis::tell(&sound, &options, before)
        }
        Action::Partials { file: None, playing, options } => {
            let (sound, before) = playing.sound(session)?;
            partials::tell(&sound, &options, before)
        }
        Action::Movement { file: None, playing, options } => {
            let (sound, before) = playing.sound(session)?;
            movement::tell(&sound, &options, before)
        }
        Action::Play { playing } => {
            let notes: Vec<protocol::PlayedNote> = playing
                .played()?
                .into_iter()
                .filter_map(|timed| match timed.played {
                    calmsynth_engine::Played::Pressed { key, velocity } => Some(protocol::PlayedNote {
                        seconds: timed.seconds,
                        key,
                        velocity: Some(velocity),
                        pedal: None,
                    }),
                    calmsynth_engine::Played::Released { key } => {
                        Some(protocol::PlayedNote { seconds: timed.seconds, key, velocity: None, pedal: None })
                    }
                    calmsynth_engine::Played::Pedal { down } => {
                        Some(protocol::PlayedNote { seconds: timed.seconds, key: 0, velocity: None, pedal: Some(down) })
                    }
                    _ => None,
                })
                .collect();
            let last = notes.iter().map(|n| n.seconds).fold(0.0, f64::max);
            session.apply(Command::Play { notes })?;
            println!("Playing, {last:.2} seconds.");
            Ok(())
        }
        Action::Stop => {
            session.apply(Command::StopNotes)?;
            println!("Stopped.");
            Ok(())
        }
        Action::Save { file } => {
            session.apply(Command::SavePatch { path: absolute(&file) })?;
            println!("Saved {}.", file.display());
            Ok(())
        }
        Action::Batch { file } => {
            let text = if file == Path::new("-") {
                let mut text = String::new();
                std::io::stdin()
                    .read_to_string(&mut text)
                    .map_err(|error| format!("could not read what was typed in: {error}"))?;
                text
            } else {
                std::fs::read_to_string(&file).map_err(|error| format!("could not read {}: {error}", file.display()))?
            };
            let lines = batch_lines(&text)?;
            let before = show::lines(&session.patch(), None);
            let mut said = false;
            let mut begun = false;
            for (number, line, action) in lines {
                let done = if is_edit(&action) {
                    if !begun {
                        session.begin()?;
                        begun = true;
                    }
                    edit(session, action)
                        .map(|told| said |= told)
                        .map_err(|error| format!("line {number}: {line}: {error}"))
                } else {
                    on_session(session, action).map_err(|error| format!("line {number}: {error}"))
                };
                if let Err(error) = done {
                    if !begun {
                        return Err(error);
                    }
                    return Err(match session.abandon() {
                        Ok(()) => format!("{error}\nThe patch is as it was before the batch."),
                        Err(undone) => {
                            format!("{error}\nThe patch could not be put back as it was before the batch: {undone}")
                        }
                    });
                }
            }
            session.finish()?;
            print_changes(&before, &show::lines(&session.patch(), None), said);
            Ok(())
        }
        action => {
            let before = show::lines(&session.patch(), None);
            let said = edit(session, action)?;
            session.finish()?;
            print_changes(&before, &show::lines(&session.patch(), None), said);
            Ok(())
        }
    }
}

/// Makes a patch from a Serum preset: the batch the serum crate writes, carried out on the saw
/// patch, kept beside it, the report its description.
fn import_serum(preset: &Path, out: &Path, force: bool) -> Result<(), String> {
    if out.exists() && !force {
        return Err(format!("{} is there already; --force writes over it", out.display()));
    }
    let (batch, report) = import_serum_quietly(preset, out)?;
    println!("Made {} from {}, by the batch in {}.", out.display(), preset.display(), batch.display());
    for line in &report {
        println!("{line}");
    }
    Ok(())
}

/// Makes patches from a file of DX7 sysex (docs/cli/import-dx7.md): one voice makes `out`, and
/// several, as a bank's 32, a patch each in the folder `out`, named by number and voice. Each is
/// the DX7 flow inserted and set to the voice, the batch beside it and the report its description.
fn import_dx7(file: &Path, out: &Path, force: bool) -> Result<(), String> {
    let data = std::fs::read(file).map_err(|error| format!("could not read {}: {error}", file.display()))?;
    let read = calmsynth_dx7::read(&data)?;
    for note in &read.notes {
        println!("{note}");
    }
    let flow = dx7_flow_file()?;
    let single = read.voices.len() == 1;
    if !single {
        std::fs::create_dir_all(out).map_err(|error| format!("could not make {}: {error}", out.display()))?;
    }
    for (k, voice) in read.voices.iter().enumerate() {
        let path = if single { out.to_path_buf() } else { out.join(calmsynth_dx7::import::file_name(k + 1, voice)) };
        if path.exists() && !force {
            return Err(format!("{} is there already; --force writes over it", path.display()));
        }
        let report = import_dx7_voice(voice, &flow, &path)?;
        println!("Made {}.", path.display());
        for line in &report {
            println!("  {line}");
        }
    }
    Ok(())
}

/// Where the DX7 flow is written for imports to insert: %LOCALAPPDATA%\CalmSynth\flows\DX7.calmflow,
/// written again only where it differs from the one this CalmSynth carries.
pub fn dx7_flow_file() -> Result<PathBuf, String> {
    let base = calmsynth_protocol::data_folder().unwrap_or_else(|| std::env::temp_dir().join("CalmSynth"));
    let folder = base.join("flows");
    let path = folder.join("DX7.calmflow");
    if std::fs::read_to_string(&path).ok().as_deref() != Some(calmsynth_dx7::import::FLOW) {
        std::fs::create_dir_all(&folder).map_err(|error| format!("could not make {}: {error}", folder.display()))?;
        std::fs::write(&path, calmsynth_dx7::import::FLOW)
            .map_err(|error| format!("could not write {}: {error}", path.display()))?;
    }
    Ok(path)
}

/// Makes the patch file `out` from one DX7 voice on the flow at `flow`, writing over what is
/// there, with the batch beside it and the report its description; gives the report's lines.
pub fn import_dx7_voice(voice: &calmsynth_dx7::Voice, flow: &Path, out: &Path) -> Result<Vec<String>, String> {
    let made = calmsynth_dx7::import::import(voice, &flow.to_string_lossy());
    make(out, &made)?;
    Ok(made.report)
}

/// Makes a patch from voice `voice`, from 1, of the DX7 sysex in `file`, in the folder `folder`,
/// named for the file, the voice's number, and its name, writing over what is there, with the
/// batch beside it and the report its description; gives the patch's path, the voice's name, and the report's lines.
/// The plugin's import is this.
pub fn import_dx7_quietly(file: &Path, voice: usize, folder: &Path) -> Result<(PathBuf, String, Vec<String>), String> {
    let data = std::fs::read(file).map_err(|error| format!("could not read {}: {error}", file.display()))?;
    let read = calmsynth_dx7::read(&data)?;
    let count = read.voices.len();
    let Some(chosen) = voice.checked_sub(1).and_then(|k| read.voices.get(k)) else {
        return Err(format!(
            "{} holds {count} voice{}, not a voice {voice}",
            file.display(),
            if count == 1 { "" } else { "s" }
        ));
    };
    let flow = dx7_flow_file()?;
    std::fs::create_dir_all(folder).map_err(|error| format!("could not make {}: {error}", folder.display()))?;
    let stem = file.file_stem().map(|s| s.to_string_lossy().into_owned()).unwrap_or_default();
    let out = folder.join(format!("{stem} {}", calmsynth_dx7::import::file_name(voice, chosen)));
    let report = import_dx7_voice(chosen, &flow, &out)?;
    Ok((out, chosen.name(), report))
}

/// Makes the patch file `out` from the Serum preset at `preset`, writing over what is there, with
/// the batch that made it beside it and the report its description; gives the batch's path and the report's lines.
/// The plugin's import is this.
pub fn import_serum_quietly(preset: &Path, out: &Path) -> Result<(PathBuf, Vec<String>), String> {
    let file = std::fs::read(preset).map_err(|error| format!("could not read {}: {error}", preset.display()))?;
    let read = calmsynth_serum::read_fxp(&file)?;
    let carried = calmsynth_serum::patch::embedded(&read.chunk.state, &read.chunk.data)?;
    let patch = calmsynth_serum::patch::Patch::read(&read.chunk.state)?;
    let stem = out.file_stem().map(|s| s.to_string_lossy().into_owned()).unwrap_or_default();
    let scratch = std::env::temp_dir().join("calmsynth-import").join(&stem);
    let places = calmsynth_serum::import::Places::usual(scratch);
    let made = calmsynth_serum::import::import(&patch, &carried, &places);
    let batch = make(out, &made)?;
    // The tables and noise written for it are in the patch now; left, they gathered gigabytes.
    let _ = std::fs::remove_dir_all(&places.scratch);
    Ok((batch, made.report))
}

/// Whether a file is a Surge XT preset: an FXP whose plugin is 'cjs3'.
pub fn is_surge_preset(preset: &Path) -> bool {
    std::fs::read(preset).is_ok_and(|file| file.len() >= 20 && &file[0..4] == b"CcnK" && &file[16..20] == b"cjs3")
}

/// Makes a patch from a Surge XT preset, as `import_serum` does from a Serum one.
fn import_surge(preset: &Path, out: &Path, force: bool) -> Result<(), String> {
    if out.exists() && !force {
        return Err(format!("{} is there already; --force writes over it", out.display()));
    }
    let (batch, report) = import_surge_quietly(preset, out)?;
    println!("Made {} from {}, by the batch in {}.", out.display(), preset.display(), batch.display());
    for line in &report {
        println!("{line}");
    }
    Ok(())
}

/// Makes the patch file `out` from the Surge XT preset at `preset` (docs/cli/import-surge.md),
/// writing over what is there, with the batch beside it and the report its description; gives
/// the batch's path and the report's lines. The plugin's import is this.
pub fn import_surge_quietly(preset: &Path, out: &Path) -> Result<(PathBuf, Vec<String>), String> {
    let file = std::fs::read(preset).map_err(|error| format!("could not read {}: {error}", preset.display()))?;
    let patch = calmsynth_surge::patch::Patch::read(&file, true)?;
    let stem = out.file_stem().map(|s| s.to_string_lossy().into_owned()).unwrap_or_default();
    let scratch = std::env::temp_dir().join("calmsynth-import").join(format!("surge {stem}"));
    let places = calmsynth_surge::import::Places::usual(scratch);
    let made = calmsynth_surge::import::import(&patch, &places);
    let batch = make(out, &made)?;
    let _ = std::fs::remove_dir_all(&places.scratch);
    Ok((batch, made.report))
}

/// Makes the patch file `out` from what an import made, whichever the synth
/// (calmsynth_steps::Import; docs/cli/importing.md), writing over what is there: the batch
/// written beside it, the steps carried out on the saw patch, the macros put where the preset
/// has them, as a host loading it puts them, and the report made the description. Gives the
/// batch's path.
pub fn make(out: &Path, made: &calmsynth_steps::Import) -> Result<PathBuf, String> {
    let mut beside = out.as_os_str().to_owned();
    beside.push(".batch.txt");
    let batch = PathBuf::from(beside);
    std::fs::write(&batch, made.batch.join("\n") + "\n")
        .map_err(|error| format!("could not write {}: {error}", batch.display()))?;
    let mut session = FileSession::new(out, calmsynth_editing::saw_patch());
    session.set_macros(&made.macros.iter().map(|&(number, value, _)| (number, value)).collect::<Vec<_>>());
    build(&mut session, &made.steps).map_err(|error| format!("{error}\nThe batch is in {}.", batch.display()))?;
    describe_with(&mut session, &made.report)?;
    session.finish()?;
    Ok(batch)
}

/// Makes an import's report the patch's description, a line to a line.
fn describe_with(session: &mut FileSession, report: &[String]) -> Result<(), String> {
    session.apply(Command::SetDescription { description: Some(report.join("\n")) }).map(|_| ())
}

/// Makes the patch the steps say, straight onto the document: each step carried out as its batch
/// line would be (`edit`), its modules and ports found by name in a list kept as they are made,
/// where a line would look for them in the whole patch made afresh, which over the thousands of
/// lines of an import took most of its time.
fn build(session: &mut FileSession, steps: &[calmsynth_steps::Step]) -> Result<(), String> {
    use calmsynth_engine::ModuleId;
    use calmsynth_steps::Step;
    use std::collections::HashMap;
    // Every module by its name, whatever its case, as `show::find_module` finds one.
    let mut names: HashMap<String, u32> = session
        .current()
        .modules()
        .filter_map(|(id, _)| session.current().name(id).map(|name| (name.to_lowercase(), id.number())))
        .collect();
    let find = |names: &HashMap<String, u32>, name: &str| {
        names.get(&name.trim().to_lowercase()).copied().ok_or_else(|| format!("there is no module called \"{name}\""))
    };
    let port = |session: &FileSession, module: u32, name: &str, input: bool| -> Result<u32, String> {
        let spec = session.current().module(ModuleId::from_number(module)).ok_or("no such module")?;
        let found = if input {
            spec.inputs().iter().position(|p| p.name.eq_ignore_ascii_case(name.trim()))
        } else {
            spec.outputs().iter().position(|p| p.name.eq_ignore_ascii_case(name.trim()))
        };
        found
            .map(|p| p as u32)
            .ok_or_else(|| format!("no {} called \"{name}\"", if input { "input" } else { "output" }))
    };
    // The connection going out of a modulation, which is what combines at the input.
    let out_of = |session: &FileSession, from: u32, to: Option<u32>| {
        session
            .current()
            .connections()
            .find(|(_, c)| c.from.module.number() == from && to.is_none_or(|to| c.to.module.number() == to))
            .map(|(id, _)| id.number())
    };
    // As a batch line reads its number, so that the two make the same patch to the bit.
    let number = |v: f64| -> f32 { calmsynth_steps::number(v).parse().unwrap_or(v as f32) };
    for (at, step) in steps.iter().enumerate() {
        let failed = |error: String| format!("step {}: {}: {error}", at + 1, step.line());
        let made = |session: &mut FileSession, command| session.apply(command).map_err(failed);
        match step {
            Step::Name(name) => {
                made(session, Command::RenameInstance { name: name.clone() })?;
            }
            Step::Author(author) => {
                made(session, Command::SetAuthor { author: Some(author.clone()), tag: None })?;
            }
            Step::Remove(module) => {
                let id = find(&names, module).map_err(failed)?;
                made(session, Command::RemoveModule { module: id })?;
                names.retain(|_, &mut kept| kept != id);
            }
            Step::Insert { kind, name } | Step::InsertInto { kind, name, .. } => {
                if names.contains_key(&name.to_lowercase()) {
                    return Err(failed(format!("there is already a module called \"{name}\"")));
                }
                let flow = match step {
                    Step::InsertInto { flow, .. } => Some(find(&names, flow).map_err(failed)?),
                    _ => None,
                };
                let module_kind = kind_key(kind).map_err(failed)?;
                let id = made(session, Command::Insert { flow, module_kind, place: Place::Free })?
                    .ok_or_else(|| failed("nothing was made".into()))?;
                made(session, Command::Rename { module: id, name: name.clone() })?;
                names.insert(name.to_lowercase(), id);
            }
            Step::Rename { module, name } => {
                if names.contains_key(&name.to_lowercase()) {
                    return Err(failed(format!("there is already a module called \"{name}\"")));
                }
                let id = find(&names, module).map_err(failed)?;
                made(session, Command::Rename { module: id, name: name.clone() })?;
                names.retain(|_, &mut kept| kept != id);
                names.insert(name.to_lowercase(), id);
            }
            Step::Voicing { module, per_voice } => {
                let module = find(&names, module).map_err(failed)?;
                let voicing = if *per_voice { protocol::Voicing::PerVoice } else { protocol::Voicing::Global };
                made(session, Command::SetVoicing { module, voicing })?;
            }
            Step::Set { module, input, value } => {
                let module = find(&names, module).map_err(failed)?;
                let port = port(session, module, input, true).map_err(failed)?;
                made(session, Command::SetRest { module, port, value: number(*value) })?;
            }
            Step::Setting { module, setting, value } => {
                let id = find(&names, module).map_err(failed)?;
                let settings = calmsynth_editing::settings_of(session.current(), ModuleId::from_number(id));
                let found = settings
                    .iter()
                    .find(|s| s.name.eq_ignore_ascii_case(setting.trim()))
                    .ok_or_else(|| failed(format!("no setting called \"{setting}\"")))?;
                let value = setting_change(&found.value, value).map_err(failed)?;
                made(session, Command::SetSetting { module: id, setting: found.name.clone(), value })?;
                // A flow given voices of its own makes a note within it.
                if found.name == "voicing" {
                    names = session
                        .current()
                        .modules()
                        .filter_map(|(id, _)| session.current().name(id).map(|name| (name.to_lowercase(), id.number())))
                        .collect();
                }
            }
            // A metamodule's meta output to a module's meta input: it governs the module.
            Step::Connect { from, output, to, input }
                if output.eq_ignore_ascii_case("meta") && input.eq_ignore_ascii_case("meta") =>
            {
                let (from, to) = (find(&names, from).map_err(failed)?, find(&names, to).map_err(failed)?);
                made(session, Command::Govern { from, to })?;
            }
            Step::Connect { from, output, to, input } => {
                let (from, to) = (find(&names, from).map_err(failed)?, find(&names, to).map_err(failed)?);
                let from = End { module: from, port: port(session, from, output, false).map_err(failed)? };
                let to = End { module: to, port: port(session, to, input, true).map_err(failed)? };
                made(session, Command::Connect { from, to, side: protocol::Side::Both })?;
            }
            Step::Modulate { from, output, to, input, minimum, maximum, name } => {
                if names.contains_key(&name.to_lowercase()) {
                    return Err(failed(format!("there is already a module called \"{name}\"")));
                }
                let (from, to) = (find(&names, from).map_err(failed)?, find(&names, to).map_err(failed)?);
                let from = End { module: from, port: port(session, from, output, false).map_err(failed)? };
                let to = End { module: to, port: port(session, to, input, true).map_err(failed)? };
                let before = session.current().modules().map(|(id, _)| id.number()).max().unwrap_or(0);
                made(
                    session,
                    Command::Modulate {
                        from,
                        to,
                        side: protocol::Side::Both,
                        minimum: number(*minimum),
                        maximum: number(*maximum),
                    },
                )?;
                // Modules are numbered upward, so the modulation is the newest.
                let modulation = session
                    .current()
                    .modules()
                    .filter(|(id, spec)| id.number() > before && spec.is_modulation())
                    .map(|(id, _)| id.number())
                    .max()
                    .ok_or_else(|| {
                        failed("the connection is made straight, by no modulation, so there is nothing to name".into())
                    })?;
                made(session, Command::Rename { module: modulation, name: name.clone() })?;
                names.insert(name.to_lowercase(), modulation);
            }
            Step::Combines { modulation, multiplies } => {
                let id = find(&names, modulation).map_err(failed)?;
                let connection = out_of(session, id, None).ok_or_else(|| failed("nothing goes out of it".into()))?;
                let combines = if *multiplies { protocol::Combines::Multiplies } else { protocol::Combines::Adds };
                made(session, Command::SetCombines { connection, combines })?;
            }
            Step::Disconnect { from, to } => {
                let (from, to) = (find(&names, from).map_err(failed)?, find(&names, to).map_err(failed)?);
                let connection = out_of(session, from, Some(to))
                    .ok_or_else(|| failed("nothing goes straight between them".into()))?;
                made(session, Command::RemoveConnection { connection })?;
            }
            Step::Wavetable { module, file } => {
                let module = find(&names, module).map_err(failed)?;
                made(session, Command::LoadWavetable { module, path: absolute(Path::new(file)) })?;
            }
            Step::Sample { module, file } => {
                let module = find(&names, module).map_err(failed)?;
                made(session, Command::LoadSample { module, path: absolute(Path::new(file)) })?;
            }
            Step::Mono { glide } => {
                let mono = if *glide { "mono with glide" } else { "mono retriggering" };
                made(session, note_setting(&session.patch(), "polyphony", mono)?)?;
            }
            Step::Mute(module) => {
                let module = find(&names, module).map_err(failed)?;
                made(session, Command::SetMuted { module, muted: true })?;
            }
            Step::Bypass(module) => {
                let module = find(&names, module).map_err(failed)?;
                made(session, Command::SetBypassed { module, bypassed: true })?;
            }
            Step::GlideTime(seconds) => {
                made(session, note_setting(&session.patch(), "glide by", "time")?)?;
                let time = calmsynth_steps::number(*seconds);
                made(session, note_setting(&session.patch(), "glide time", &time)?)?;
            }
            Step::GlideHalfway(halfway) => {
                let halfway = calmsynth_steps::number(*halfway);
                made(session, note_setting(&session.patch(), "glide halfway", &halfway)?)?;
            }
            Step::GlideAlways => {
                made(session, note_setting(&session.patch(), "glide always", "on")?)?;
            }
            Step::GlideFromLast => {
                made(session, note_setting(&session.patch(), "smart glide", "from the last note")?)?;
            }
            Step::InsertFlow { file } => {
                made(
                    session,
                    Command::InsertFlow { path: absolute(Path::new(file)), flow: None, place: None, replace: None },
                )?;
                // Everything the flow brought, by its name.
                names = session
                    .current()
                    .modules()
                    .filter_map(|(id, _)| session.current().name(id).map(|name| (name.to_lowercase(), id.number())))
                    .collect();
            }
            Step::Tidy => {
                session.tidy().map_err(failed)?;
                names = session
                    .current()
                    .modules()
                    .filter_map(|(id, _)| session.current().name(id).map(|name| (name.to_lowercase(), id.number())))
                    .collect();
            }
            // Rare, where a table could not be written: as the batch line does it.
            Step::Harmonics { .. } => {
                for (number, line, action) in batch_lines(&step.line())? {
                    edit(session, action).map_err(|error| format!("line {number}: {line}: {error}"))?;
                }
            }
        }
    }
    Ok(())
}

/// Brings each patch file, and each .calmsynth file of each folder, to the format this
/// CalmSynth writes, saying of each what was done; a file that cannot be read is left as it is
/// and the rest are gone on with.
fn migrate(paths: &[PathBuf]) -> Result<(), String> {
    let mut files = Vec::new();
    for path in paths {
        if path.is_dir() {
            let entries =
                std::fs::read_dir(path).map_err(|error| format!("could not read {}: {error}", path.display()))?;
            let mut found: Vec<PathBuf> = entries
                .filter_map(|entry| entry.ok().map(|entry| entry.path()))
                .filter(|file| file.extension().is_some_and(|extension| extension == "calmsynth"))
                .collect();
            found.sort();
            files.extend(found);
        } else {
            files.push(path.clone());
        }
    }
    if files.is_empty() {
        return Err("there are no patch files there".into());
    }
    let mut refused = 0;
    for file in &files {
        match migrate_file(file) {
            Ok(Some((from, kept))) => println!(
                "{}: brought from format {from} to format {}; as it was, it is kept in {}.",
                file.display(),
                calmsynth_patchfile::FORMAT,
                kept.display()
            ),
            Ok(None) => println!("{}: in format {} already.", file.display(), calmsynth_patchfile::FORMAT),
            Err(error) => {
                refused += 1;
                println!("{}: left as it is: {error}", file.display());
            }
        }
    }
    if refused == 0 { Ok(()) } else { Err(format!("{refused} of {} could not be brought over", files.len())) }
}

/// Brings one patch file to this format: the format it was in and where it is kept as it was,
/// or nothing where it is in this format already.
fn migrate_file(file: &std::path::Path) -> Result<Option<(u32, PathBuf)>, String> {
    let text = std::fs::read_to_string(file).map_err(|error| format!("could not read it: {error}"))?;
    let saved = calmsynth_patchfile::from_text(&text)?;
    if saved.calmsynth == calmsynth_patchfile::FORMAT {
        return Ok(None);
    }
    // Loaded, which brings it over, and saved as a patch is saved now, crediting whom it did.
    let patch = calmsynth_patchfile::load(&saved)?;
    let mut now = calmsynth_patchfile::save(&patch, saved.name.as_deref()).with_about(&saved.about());
    now.macros = saved.macros.clone();
    let now = calmsynth_patchfile::to_text(&now);
    let mut kept = file.as_os_str().to_owned();
    kept.push(".before");
    let kept = PathBuf::from(kept);
    if kept.exists() {
        return Err(format!("{} is there already", kept.display()));
    }
    std::fs::write(&kept, &text).map_err(|error| format!("could not keep it as it was: {error}"))?;
    std::fs::write(file, now).map_err(|error| format!("could not write it: {error}"))?;
    Ok(Some((saved.calmsynth, kept)))
}

/// A batch's commands, each with its line's number and words, all read before any is carried
/// out, so that a line that cannot be read changes nothing. A byte order mark at the start, as
/// PowerShell puts on what it pipes, is left out.
fn batch_lines(text: &str) -> Result<Vec<(usize, String, Action)>, String> {
    let mut lines = Vec::new();
    for (number, line) in text.trim_start_matches('\u{feff}').lines().enumerate() {
        let number = number + 1;
        let line = line.trim();
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        let words = split_words(line).map_err(|error| format!("line {number}: {error}"))?;
        let parsed = Line::try_parse_from(words).map_err(|error| format!("line {number}: {}", error.render()))?;
        if matches!(
            parsed.action,
            Action::Batch { .. }
                | Action::New { .. }
                | Action::Instances
                | Action::Migrate { .. }
                | Action::Import { .. }
        ) {
            return Err(format!("line {number}: not inside a batch"));
        }
        lines.push((number, line.to_string(), parsed.action));
    }
    Ok(lines)
}

pub(crate) fn is_edit(action: &Action) -> bool {
    if let Action::Table { what } = action {
        return what.edits();
    }
    !matches!(
        action,
        Action::Show { .. }
            | Action::Describe { .. }
            | Action::Kinds { .. }
            | Action::Render(_)
            | Action::Compare { .. }
            | Action::Play { .. }
            | Action::Stop
            | Action::Save { .. }
            | Action::Instances
            | Action::Analyze { .. }
            | Action::Partials { .. }
            | Action::Differ { .. }
            | Action::Movement { .. }
            | Action::Sweep(_)
            | Action::Fit(_)
            | Action::Tutorial { .. }
    )
}

/// Compares a sound with a target and says it, as `compare` and `differ` do: lined up and
/// levelled unless told not to, with the sound so made written and pictured where asked.
fn compared(
    sound: &analysis::Sound,
    target: &analysis::Sound,
    args: &compare::CompareArgs,
    mut before: Vec<said::Said>,
) -> Result<(), String> {
    let (comparison, lined) = compare::compare(sound, target, args);
    before.extend(compare::said(&comparison, target.rate));
    said::emit(args.options.json, args.options.tree, &comparison, &before)?;
    if let Some(out) = &args.out {
        calmsynth_render::wav::write(out, lined.rate, &lined.left, &lined.right)
            .map_err(|error| format!("could not write {}: {error}", out.display()))?;
        println!("rendering: {}", out.display());
    }
    if let Some(png) = &args.options.png {
        for path in compare::pictures(&lined, target, png, args.options.view())? {
            println!("spectrogram: {}", path.display());
        }
    }
    Ok(())
}

/// A choice as written: a module and its setting, and after = the options.
pub(crate) fn fit_choice(patch: &Patch, text: &str) -> Result<fit::Choice, String> {
    let (named, listed) = match text.split_once('=') {
        Some((named, listed)) => (named.trim(), Some(listed)),
        None => (text.trim(), None),
    };
    let words: Vec<&str> = named.split_whitespace().collect();
    for split in (1..words.len()).rev() {
        let (module, setting) = (words[..split].join(" "), words[split..].join(" "));
        let Ok(found) = show::find_module(patch, &module) else { continue };
        let Some(s) = found.settings.iter().find(|s| s.name.eq_ignore_ascii_case(&setting)) else {
            continue;
        };
        let words: Vec<String> = match (listed, &s.value) {
            (Some(listed), _) => listed.split(',').map(|w| w.trim().to_string()).collect(),
            (None, SettingValue::Choice { options, .. }) => options.clone(),
            (None, SettingValue::Switch { .. }) => vec!["off".into(), "on".into()],
            (None, SettingValue::Whole { least, most, .. }) if most - least < 16 => {
                (*least..=*most).map(|n| n.to_string()).collect()
            }
            _ => return Err(format!("\"{text}\": say its options after =, joined by commas")),
        };
        let options =
            words.into_iter().map(|w| setting_change(&s.value, &w).map(|c| (w, c))).collect::<Result<Vec<_>, _>>()?;
        return Ok(fit::Choice { module: found.id, name: found.name.clone(), setting: s.name.clone(), options });
    }
    Err(format!("\"{text}\" names no module's setting"))
}

fn fit_command(session: &mut dyn Session, args: FitArgs) -> Result<(), String> {
    if let Some(setup) = &args.setup {
        return fitjob::run(session, setup);
    }
    if args.targets.is_empty() {
        return Err("say what to fit to, with --target".into());
    }
    let (document, patch) = session.copy()?;
    let mut macros = session.macros();
    macros.retain(|(number, _)| !args.macros.iter().any(|(given, _)| given == number));
    macros.extend_from_slice(&args.macros);
    let parameters =
        args.params.iter().map(|text| fit::parameter(&patch, &macros, text)).collect::<Result<Vec<_>, _>>()?;
    let targets = args
        .targets
        .iter()
        .map(|text| {
            let (note, file) = text
                .split_once('=')
                .ok_or_else(|| format!("\"{text}\": a target is a note, =, and a WAV file, as \"C3=target.wav\""))?;
            let played = play::notes(note.trim(), args.length, 0.0, args.velocity)?;
            let sound = analysis::Sound::read(Path::new(file.trim()))?;
            Ok(fit::Target::new(note.trim().to_string(), played, sound))
        })
        .collect::<Result<Vec<_>, String>>()?;
    let choices = args.choices.iter().map(|text| fit_choice(&patch, text)).collect::<Result<Vec<_>, _>>()?;
    let combinations: usize = choices.iter().map(|c| c.options.len()).product();
    if combinations > 64 {
        return Err(format!("{combinations} combinations of choices is more than 64; name fewer options"));
    }
    if parameters.is_empty() && args.table.is_none() && choices.is_empty() {
        return Err("say what to fit: --param for a parameter, --table for a wavetable oscillator's table".into());
    }
    let table = args
        .table
        .as_deref()
        .map(|module| {
            tablefit::TableFit::new(
                &patch,
                module,
                args.table_frames,
                args.table_smooth,
                args.table_levels,
                args.table_until,
            )
        })
        .transpose()?;
    let prepared = table.as_ref().map(|t| tablefit::prepare(t, &targets, args.table_harmonics)).transpose()?;
    let n = parameters.len();
    let budget = args.budget.unwrap_or(100 + 150 * n);
    let population = args.population.unwrap_or_else(|| cmaes::population(n));
    for p in &parameters {
        if p.found.unit == "semitones" {
            println!(
                "{} is a pitch: a spectral distance is rough along pitch, so measure the target's with analyze and set it rather than fit it",
                p.found.full
            );
        }
        if p.found.now < p.low || p.found.now > p.high {
            println!(
                "{} stands at {}, outside its range, and is started from the nearer end",
                p.found.full,
                sweep::number(p.found.now)
            );
        }
    }
    let notes = format!("{} note{}", targets.len(), if targets.len() == 1 { "" } else { "s" });
    if let (Some(t), Some(p)) = (&table, &prepared) {
        let periods: Vec<String> = targets
            .iter()
            .zip(p.periods())
            .map(|(target, period)| format!("{} at {:.2} Hz", target.note, f64::from(target.sound.rate) / period))
            .collect();
        println!(
            "The table of {}: {} frames of {} harmonics, solved for each candidate; the targets' pitches {}.",
            t.name,
            t.frames,
            p.harmonics(),
            periods.join(", ")
        );
    }
    if n == 0 {
        println!("Solving the table alone, to {notes}.");
    } else {
        println!(
            "Fitting {n} parameter{} to {notes}, {population} candidates a generation, at most {budget} evaluations.",
            if n == 1 { "" } else { "s" },
        );
    }
    let settings = fit::Settings {
        align: !args.no_align,
        level: !args.no_level,
        worst: args.worst,
        options: cmaes::Options {
            sigma: args.spread,
            budget,
            population: Some(population),
            seed: args.seed,
            tolerance: 1e-4,
            scales: None,
            stop: None,
        },
    };
    let aim = table.as_ref().zip(prepared.as_ref());
    // Each combination of choices briefly, measured against the patch as it stands; then the
    // best in full, from where its brief fit came to.
    let mut chosen: Vec<(usize, usize)> = Vec::new();
    let original = document.clone();
    let began: Vec<f64> = parameters.iter().map(|p| p.value(p.place(p.found.now))).collect();
    let baseline = (!choices.is_empty()).then(|| fit::baseline(&document, &macros, &targets, &settings));
    let (document, parameters) = if choices.is_empty() {
        (document, parameters)
    } else {
        let baseline = baseline.as_deref().unwrap_or_default();
        let brief = fit::Settings {
            options: cmaes::Options {
                budget: args.choice_budget.unwrap_or(budget / 4).max(population),
                ..settings.options.clone()
            },
            ..settings
        };
        println!("Trying {combinations} combinations of choices, {} evaluations each.", brief.options.budget);
        let (tried, started, picks) =
            fit::choose(&document, &macros, &parameters, &targets, aim, &brief, &choices, baseline, |said, value| {
                match value {
                    Some(value) => println!("{said}: {value:.3} of where it began"),
                    None => println!("{said}: not played"),
                }
            })?;
        chosen = picks.iter().copied().enumerate().collect();
        let said: Vec<String> = chosen
            .iter()
            .map(|&(c, pick)| format!("{} {} {}", choices[c].name, choices[c].setting, choices[c].options[pick].0))
            .collect();
        println!("Fitting {} in full.", said.join(", "));
        (tried, started)
    };
    let fitted = fit::fit(&document, &macros, &parameters, &targets, aim, &settings, baseline.as_deref(), |g, _| {
        if g.number % 10 == 0 {
            println!(
                "generation {}, {} evaluations: the best {:.3} of where it began, the cloud {:.3} of the ranges across",
                g.number, g.evaluations, g.best, g.spread
            );
        }
    })?;
    println!(
        "Stopped after {} evaluations, {}. The fit is {:.3} of where it began.",
        fitted.evaluations,
        match fitted.stopped {
            Some(cmaes::Stopped::Budget) => "its budget spent",
            Some(cmaes::Stopped::Settled) => "the cloud settled",
            Some(cmaes::Stopped::Still) => "the best no longer moving",
            Some(cmaes::Stopped::Exact) => "the targets met exactly",
            Some(cmaes::Stopped::Asked) => "told to stop",
            None => "nothing to search",
        },
        fitted.value
    );
    if let Some((began, ended)) = fitted.kept_by_ear {
        println!(
            "Its best by its own measure was heard further from the targets, {ended:.1} dB against {began:.1} where it began, so the patch stays where it began."
        );
    }
    let mut commands: Vec<String> = chosen
        .iter()
        .map(|&(c, pick)| {
            let quoted = |s: &str| if s.contains(' ') { format!("\"{s}\"") } else { s.to_string() };
            format!(
                "setting {} {} {}",
                quoted(&choices[c].name),
                quoted(&choices[c].setting),
                quoted(&choices[c].options[pick].0)
            )
        })
        .collect();
    for (p, (&start, &place)) in parameters.iter().zip(began.iter().zip(&fitted.places)) {
        let unit = if p.found.unit.is_empty() { String::new() } else { format!(" {}", p.found.unit) };
        let edge = if place < 0.01 || place > 0.99 {
            "; at the edge of its range, which a wider range may take further"
        } else {
            ""
        };
        println!(
            "{}: {}{unit} to {}{unit}, of {} to {}{edge}",
            p.found.full,
            sweep::number(start),
            sweep::number(p.value(place)),
            sweep::number(p.low),
            sweep::number(p.high)
        );
        commands.push(p.found.knob.command(&p.found, p.value(place)));
    }
    // Each note, at the start and the end, with the heard distance beside the fit's own.
    let at = |places: &[f64]| -> Result<(calmsynth_engine::Document, Vec<(usize, f32)>), String> {
        let (mut d, mut m) = (document.clone(), macros.clone());
        for (p, &place) in parameters.iter().zip(places) {
            p.found.knob.set(&mut d, &mut m, p.value(place))?;
        }
        Ok((d, m))
    };
    // Where it began: the patch as it stood, before any choice.
    let (first, first_macros) = (original, macros.clone());
    let (mut last, last_macros) = at(&fitted.places)?;
    if let (Some(t), Some(solved)) = (&table, &fitted.table) {
        last = tablefit::with_table(&last, t.module, std::sync::Arc::new(solved.to_wavetable()), "fitted")?;
        let each: Vec<String> = (0..solved.frames())
            .map(|f| {
                let m = solved.measure(f);
                format!("{} brightness {:.1}", f + 1, m.brightness)
            })
            .collect();
        println!("{}'s table, each frame's mean harmonic by power: {}", t.name, each.join(", "));
    }
    let (mut heard_last, mut heard_first) = (0.0, 0.0);
    for (t, target) in targets.iter().enumerate() {
        let heard = |d: &calmsynth_engine::Document, m: &[(usize, f32)]| -> Result<f64, String> {
            let sound = fit::played(d, m, target, &settings)?;
            Ok(regions::regions(&sound.mid(), &target.sound.mid(), target.sound.rate).mean_db)
        };
        let (b, a) = (fitted.before[t], fitted.after[t]);
        let (after, before) = (heard(&last, &last_macros)?, heard(&first, &first_macros)?);
        heard_last += after;
        heard_first += before;
        println!(
            "{}: heard {:.2} dB apart, from {:.2}; convergence {:.3}, from {:.3}; magnitudes {:.1} dB apart, from {:.1}",
            target.note, after, before, a.convergence, b.convergence, a.mean_db, b.mean_db
        );
    }
    // The fit's start has its table solved afresh, so even where the fit keeps to its start, what
    // it ends with can be heard further off than the patch as it stood, with its own table.
    if args.keep && heard_last > heard_first {
        println!(
            "That is heard further from the targets than the patch as it stood, {:.2} dB against {:.2}, so nothing is kept.",
            heard_last / targets.len() as f64,
            heard_first / targets.len() as f64
        );
    } else if args.keep {
        let mut edits: Vec<_> =
            parameters.iter().zip(&fitted.places).filter_map(|(p, &place)| p.found.knob.edit(p.value(place))).collect();
        for &(c, pick) in &chosen {
            edits.insert(
                0,
                Command::SetSetting {
                    module: choices[c].module,
                    setting: choices[c].setting.clone(),
                    value: choices[c].options[pick].1.clone(),
                },
            );
        }
        if let (Some(t), Some(solved)) = (&table, &fitted.table) {
            // Through a file, which a live instance reads as a file session does.
            let path = std::env::temp_dir().join(format!("{} fitted.wav", t.name));
            std::fs::write(&path, calmsynth_wavetables::wav::to_wav(solved))
                .map_err(|error| format!("could not write {}: {error}", path.display()))?;
            edits.push(Command::LoadWavetable { module: t.module, path: absolute(&path) });
        }
        let instance = session.patch();
        let edits = edits
            .into_iter()
            .map(|edit| session::to_instance(&patch, &instance, edit))
            .collect::<Result<Vec<_>, _>>()
            .map_err(|error| format!("the fit could not be kept: {error}"))?;
        let before = show::lines(&instance, None);
        session.begin()?;
        for edit in edits {
            if let Err(error) = session.apply(edit) {
                session.abandon()?;
                return Err(format!("the fit could not be kept: {error}"));
            }
        }
        session.finish()?;
        print_changes(&before, &show::lines(&session.patch(), None), false);
        if parameters.iter().any(|p| matches!(p.found.knob, knob::Knob::Macro(_))) {
            println!(
                "A macro is the host's, not the patch's, so set it there: {}",
                commands.iter().filter(|c| c.starts_with("--macro")).cloned().collect::<Vec<_>>().join(" ")
            );
        }
    } else {
        let table_too = if table.is_some() { " (the table only so)" } else { "" };
        println!("To keep it, run again with --keep{table_too}, or: {}", commands.join("; "));
    }
    Ok(())
}

/// The steps of a sweep: each value, and the patch and macros it is played with.
fn sweep_steps(
    session: &mut dyn Session,
    args: &SweepArgs,
) -> Result<(Vec<sweep::Step>, sweep::Spacing, String, String), String> {
    let (document, patch) = session.copy()?;
    let mut macros = session.macros();
    macros.retain(|(number, _)| !args.playing.macros.iter().any(|(given, _)| given == number));
    macros.extend_from_slice(&args.playing.macros);
    let values = args.values.as_deref().map(str::trim);
    let range = values.and_then(|v| v.split_once("..")).map(|(from, to)| {
        let read = |t: &str| {
            t.trim()
                .parse::<f64>()
                .ok()
                .filter(|v| v.is_finite())
                .ok_or_else(|| format!("\"{}\" is not a number", t.trim()))
        };
        Ok::<_, String>((read(from)?, read(to)?))
    });
    let range = range.transpose()?;
    let list: Option<Vec<String>> = match (values, range) {
        (Some(v), None) => Some(v.split(',').map(|t| t.trim().to_string()).collect()),
        _ => None,
    };
    let spacing_for = |unit: &str, low: f64| match args.spacing {
        Some(SpacingArg::Even) => sweep::Spacing::Even,
        Some(SpacingArg::Ratio) => sweep::Spacing::Ratio,
        None if knob::by_ratio(unit, low) => sweep::Spacing::Ratio,
        None => sweep::Spacing::Even,
    };
    let numbers = |unit: &str| -> Result<(Vec<f64>, sweep::Spacing), String> {
        match (range, &list) {
            (Some((from, to)), _) => {
                if args.steps < 2 {
                    return Err("a sweep from one value to another has 2 steps or more".into());
                }
                let spacing = spacing_for(unit, from.min(to));
                if spacing == sweep::Spacing::Ratio && from.min(to) <= 0.0 {
                    return Err("a sweep by ratio is between two values above 0".into());
                }
                Ok((sweep::spread(from, to, args.steps, spacing), spacing))
            }
            (None, Some(list)) => {
                let values = list
                    .iter()
                    .map(|t| t.parse::<f64>().map_err(|_| format!("\"{t}\" is not a number")))
                    .collect::<Result<Vec<_>, _>>()?;
                let low = values.iter().copied().fold(f64::MAX, f64::min);
                Ok((values, spacing_for(unit, low)))
            }
            (None, None) => Err("say the values: from..to, as 200..8000, or values joined by commas".into()),
        }
    };
    let mut steps = Vec::new();
    if let Some(found) = knob::find(&patch, &macros, &args.module, &args.what)? {
        let (values, spacing) = numbers(&found.unit)?;
        for v in values {
            let (mut changed, mut played) = (document.clone(), macros.clone());
            found.knob.set(&mut changed, &mut played, v)?;
            let value =
                if found.unit.is_empty() { sweep::number(v) } else { format!("{} {}", sweep::number(v), found.unit) };
            steps.push(sweep::Step {
                label: format!("{} {value}", found.short),
                coordinate: Some(spacing.coordinate(v)),
                document: changed,
                macros: played,
            });
        }
        return Ok((steps, spacing, found.unit, found.full));
    }
    // A setting that is not a number: whole, a choice, a switch, a key, or a formula.
    let module = show::find_module(&patch, &args.module)?;
    let setting =
        module.settings.iter().find(|s| s.name.eq_ignore_ascii_case(args.what.trim())).ok_or("no such setting")?;
    let set = |change: SettingChange| {
        let mut changed = document.clone();
        calmsynth_editing::edit(
            &mut changed,
            Command::SetSetting { module: module.id, setting: setting.name.clone(), value: change },
        )?;
        Ok::<_, String>(changed)
    };
    let mut spacing = sweep::Spacing::Even;
    match (&setting.value, range, &list) {
        (SettingValue::Whole { least, most, .. }, Some(_), _) => {
            let (values, s) = numbers("")?;
            spacing = s;
            let mut wholes: Vec<i64> = values.iter().map(|v| (v.round() as i64).clamp(*least, *most)).collect();
            wholes.dedup();
            for v in wholes {
                steps.push(sweep::Step {
                    label: format!("{} {v}", setting.name),
                    coordinate: Some(spacing.coordinate(v as f64)),
                    document: set(SettingChange::Whole { value: v })?,
                    macros: macros.clone(),
                });
            }
        }
        (value, None, list) => {
            let texts: Vec<String> = match (value, list) {
                (_, Some(list)) => list.clone(),
                (SettingValue::Choice { options, .. }, None) => options.clone(),
                (SettingValue::Switch { .. }, None) => vec!["off".into(), "on".into()],
                _ => return Err("say the values: from..to, or values joined by commas".into()),
            };
            for text in texts {
                let change = setting_change(value, &text)?;
                let coordinate = match change {
                    SettingChange::Whole { value } => Some(value as f64),
                    _ => None,
                };
                steps.push(sweep::Step {
                    label: format!("{} {text}", setting.name),
                    coordinate,
                    document: set(change)?,
                    macros: macros.clone(),
                });
            }
        }
        (_, Some(_), _) => {
            return Err(format!("\"{}\" is not a number, so it is swept by its values joined by commas", setting.name));
        }
    }
    Ok((steps, spacing, String::new(), format!("{} {}", module.name, setting.name)))
}

fn sweep(session: &mut dyn Session, args: SweepArgs) -> Result<(), String> {
    if !args.playing.taps.is_empty() {
        return Err("a sweep does not tap; render one step with --tap instead".into());
    }
    let target = args.against.as_deref().map(analysis::Sound::read).transpose()?;
    let mut measures = args.measure.iter().map(|m| sweep::Measure::parse(m)).collect::<Result<Vec<_>, _>>()?;
    if measures.is_empty() {
        measures = vec![sweep::Measure::Loudness, sweep::Measure::Pitch, sweep::Measure::Brightness];
        if target.is_some() {
            measures.insert(0, sweep::Measure::Heard);
        }
    }
    if target.is_none() && measures.iter().any(|m| m.needs_target()) {
        return Err("heard and distance are measured against a target, given by --against".into());
    }
    let (steps, spacing, unit, swept) = sweep_steps(session, &args)?;
    let rate = target.as_ref().map_or_else(|| args.playing.rate(session), |t| t.rate);
    let played = args.playing.played()?;
    let result = sweep::sweep(&steps, rate, &played, args.playing.tail(), &measures, target.as_ref())?;
    if args.json {
        println!("{}", serde_json::to_string_pretty(&result).map_err(|e| e.to_string())?);
        return Ok(());
    }
    println!(
        "Swept {swept} over {} steps{}.",
        steps.len(),
        match spacing {
            sweep::Spacing::Ratio => ", each the same ratio from the last",
            sweep::Spacing::Even => "",
        }
    );
    for line in sweep::lines(&result, &measures, spacing, &unit) {
        println!("{line}");
    }
    Ok(())
}

fn print_changes(before: &[String], after: &[String], said: bool) {
    for line in changes_said(show::changes(before, after), said) {
        println!("{line}");
    }
}

/// What to say of an edit: the patch's lines that changed, or, where none did, that nothing
/// changed. A table's or a sample's contents are not in the patch's lines, so where the edit
/// has `said` such a change itself, no changed lines does not mean nothing changed.
fn changes_said(changes: Vec<String>, said: bool) -> Vec<String> {
    if changes.is_empty() && !said { vec!["Nothing changed.".into()] } else { changes }
}

/// A line cut into words at spaces, keeping what is inside double quotes together.
pub(crate) fn split_words(line: &str) -> Result<Vec<String>, String> {
    let (mut words, mut word, mut quoted, mut any) = (Vec::new(), String::new(), false, false);
    for c in line.chars() {
        match c {
            '"' => {
                quoted = !quoted;
                any = true;
            }
            c if c.is_whitespace() && !quoted => {
                if any {
                    words.push(std::mem::take(&mut word));
                    any = false;
                }
            }
            c => {
                word.push(c);
                any = true;
            }
        }
    }
    if quoted {
        return Err("a quote is not closed".into());
    }
    if any {
        words.push(word);
    }
    Ok(words)
}

/// Carries out one edit, and says which module it made. Gives whether it said a change that the
/// patch's lines do not show: a table's, or what a file brought.
pub(crate) fn edit(session: &mut dyn Session, action: Action) -> Result<bool, String> {
    let action = match action {
        Action::Table { what } => return table::edit(session, what).map(|()| true),
        Action::Tidy => {
            let said = session.tidy()?;
            if said.is_empty() {
                println!("Nothing to tidy.");
            }
            for line in said {
                println!("{line}");
            }
            return Ok(true);
        }
        other => other,
    };
    let patch = session.lookup();
    let module = |name: &str| show::find_module(&patch, name);
    // What a file brings, said once it is in: the table of the module it went to, or the file.
    let mut table_of = None;
    let mut loaded = None;
    // The name for the modulation a connection makes, given before it is made.
    let mut naming = None;
    // The name for a module an insert makes.
    let mut calling = None;
    if let Action::Insert { name: Some(name), .. }
    | Action::MakeFlow { name: Some(name), .. }
    | Action::InsertFlow { name: Some(name), .. } = &action
    {
        if show::find_module(&patch, name).is_ok() {
            return Err(format!("there is already a module called \"{name}\""));
        }
        calling = Some(name.clone());
    }
    if let Action::Connect { name: Some(name), .. } | Action::Modulate { name: Some(name), .. } = &action {
        if show::find_module(&patch, name).is_ok() {
            return Err(format!("there is already a module called \"{name}\""));
        }
        naming = Some(name.clone());
    }
    let command = match action {
        // A metamodule's meta output to a module's meta input: it governs the module.
        Action::Connect { from, output, to, input, .. }
            if output.eq_ignore_ascii_case("meta") && input.eq_ignore_ascii_case("meta") =>
        {
            Command::Govern { from: module(&from)?.id, to: module(&to)?.id }
        }
        Action::Connect { from, output, to, input, side: to_side, .. } => Command::Connect {
            from: output_end(&patch, &from, &output)?,
            to: input_end(&patch, &to, &input)?,
            side: side(to_side),
        },
        Action::Modulate { from, output, to, input, minimum, maximum, side: to_side, .. } => Command::Modulate {
            from: output_end(&patch, &from, &output)?,
            to: input_end(&patch, &to, &input)?,
            side: side(to_side),
            minimum,
            maximum,
        },
        Action::Depth { connection, minimum, maximum } => {
            let connection = show::connection_named(&patch, &connection)?;
            let through = show::through(&patch, connection)
                .ok_or(format!("connection {connection} is not through a modulation"))?;
            let id = through.modulation.id;
            for (port, value) in [(1, minimum), (2, maximum)] {
                session.apply(Command::SetRest { module: id, port, value })?;
            }
            return Ok(false);
        }
        Action::Disconnect { connection } => {
            let connection = show::connection_named(&patch, &connection)?;
            Command::RemoveConnection { connection }
        }
        Action::Remove { module: name } => Command::RemoveModule { module: module(&name)?.id },
        Action::Swap { a, b } => Command::SwapModules { a: module(&a)?.id, b: module(&b)?.id },
        Action::Move { module: name, place } => {
            Command::MoveModule { module: module(&name)?.id, place: place_of(&patch, place)? }
        }
        Action::Rewire { connection, from, to, side: to_side } => {
            let connection = show::connection_named(&patch, &connection)?;
            let split = |text: &str| {
                text.split_once(',')
                    .map(|(module, port)| (module.trim().to_string(), port.trim().to_string()))
                    .ok_or_else(|| format!("\"{text}\" is not a module and a port, as \"lfo2,out\""))
            };
            match (from, to) {
                (Some(from), None) => {
                    let (name, port) = split(&from)?;
                    Command::MoveConnection {
                        connection,
                        from: Some(output_end(&patch, &name, &port)?),
                        to: None,
                        side: protocol::Side::Both,
                    }
                }
                (None, Some(to)) => {
                    let (name, port) = split(&to)?;
                    Command::MoveConnection {
                        connection,
                        from: None,
                        to: Some(input_end(&patch, &name, &port)?),
                        side: side(to_side),
                    }
                }
                _ => return Err("give --from or --to".into()),
            }
        }
        Action::SwapConnections { a, b } => {
            Command::SwapConnections { a: show::connection_named(&patch, &a)?, b: show::connection_named(&patch, &b)? }
        }
        Action::SplitPoint { module: name, point, across } => {
            Command::SplitPoint { module: module(&name)?.id, point, across }
        }
        Action::RemovePoint { module: name, point, across } => {
            Command::RemovePoint { module: module(&name)?.id, point, across }
        }
        Action::InsertFrom { file, modules, replace, place } => {
            let modules = modules.split(',').map(|name| name.trim().to_string()).collect();
            let path = absolute(&file);
            match (replace, place) {
                (Some(name), None) => Command::ReplaceFrom { path, modules, module: module(&name)?.id },
                (None, Some(place)) => Command::InsertFrom { path, modules, place: place_of(&patch, place)? },
                _ => return Err("give a place, or --replace and a module, but not both".into()),
            }
        }
        Action::Insert { kind, place, flow, .. } => Command::Insert {
            flow: flow.map(|name| module(&name).map(|m| m.id)).transpose()?,
            module_kind: kind_key(&kind)?,
            place: place_of(&patch, place)?,
        },
        Action::MakeFlow { modules, .. } => Command::MakeFlow {
            modules: modules.split(',').map(|name| module(name.trim()).map(|m| m.id)).collect::<Result<_, _>>()?,
        },
        Action::DissolveFlow { flow } => Command::DissolveFlow { module: module(&flow)?.id },
        Action::SaveFlow { flow, file } => Command::SaveFlow { module: module(&flow)?.id, path: absolute(&file) },
        Action::InsertFlow { file, into, place, replace, .. } => Command::InsertFlow {
            path: absolute(&file),
            flow: into.map(|name| module(&name).map(|m| m.id)).transpose()?,
            place: place.map(|place| place_of(&patch, place)).transpose()?,
            replace: replace.map(|name| module(&name).map(|m| m.id)).transpose()?,
        },
        Action::UpdateFlow { flow } => Command::UpdateFlow { module: module(&flow)?.id },
        Action::Randomize { module: name, category, amount, seed, may_be_silent } => {
            let seed = seed.unwrap_or_else(|| {
                std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0, |d| d.as_nanos() as u64)
            });
            if !quiet() {
                println!("Seed {seed}.");
            }
            match name {
                Some(name) => Command::Randomize {
                    module: module(&name)?.id,
                    category: category
                        .map(|c| c.split(',').map(|p| p.trim().to_string()).filter(|p| !p.is_empty()).collect())
                        .unwrap_or_default(),
                    amount,
                    seed,
                    may_be_silent,
                },
                None => Command::RandomizePatch { amount, seed, may_be_silent },
            }
        }
        Action::Pin { module: name, part } => Command::SetPinned { module: module(&name)?.id, part, pinned: true },
        Action::Unpin { module: name, part } => Command::SetPinned { module: module(&name)?.id, part, pinned: false },
        Action::Replace { module: name, kind } => {
            Command::Replace { module: module(&name)?.id, module_kind: kind_key(&kind)? }
        }
        Action::Duplicate { module: name } => Command::Duplicate { module: module(&name)?.id },
        Action::Rename { module: name, name: new } => Command::Rename { module: module(&name)?.id, name: new },
        Action::Mute { module: name, off } => Command::SetMuted { module: module(&name)?.id, muted: !off },
        Action::Solo { module: name, off } => Command::SetSoloed { module: module(&name)?.id, soloed: !off },
        Action::Bypass { module: name, off } => Command::SetBypassed { module: module(&name)?.id, bypassed: !off },
        Action::UnbypassAll => Command::ClearBypasses,
        Action::UnmuteAll => Command::ClearMutes,
        Action::UnsoloAll => Command::ClearSolos,
        Action::Name { name } => Command::RenameInstance { name },
        Action::Author { author, tag } => Command::SetAuthor { author, tag },
        Action::Description { lines } => Command::SetDescription { description: Some(lines.join("\n")) },
        Action::Set { module: name, input, value } => {
            let end = input_end(&patch, &name, &input)?;
            let input = &show::find_module(&patch, &name)?.inputs[end.port as usize];
            Command::SetRest { module: end.module, port: end.port, value: rest_value(input, &value)? }
        }
        Action::Setting { module: name, setting, value } => {
            let module = module(&name)?;
            let found =
                module.settings.iter().find(|s| s.name.eq_ignore_ascii_case(setting.trim())).ok_or_else(|| {
                    let names: Vec<_> = module.settings.iter().map(|s| s.name.as_str()).collect();
                    format!(
                        "\"{}\" has no setting called \"{setting}\"; it has {}",
                        module.name,
                        if names.is_empty() { "none".into() } else { names.join(", ") }
                    )
                })?;
            Command::SetSetting {
                module: module.id,
                setting: found.name.clone(),
                value: setting_change(&found.value, &value)?,
            }
        }
        Action::Wavetable { module: name, file } => {
            let found = module(&name)?;
            table_of = Some((found.id, found.name.clone()));
            Command::LoadWavetable { module: found.id, path: absolute(&file) }
        }
        Action::Sample { module: name, file } => {
            loaded = Some(file.display().to_string());
            Command::LoadSample { module: module(&name)?.id, path: absolute(&file) }
        }
        Action::Clip { module: name, file } => {
            Command::ImportMidiClip { module: module(&name)?.id, path: absolute(&file) }
        }
        Action::Load { file } => {
            loaded = Some(file.display().to_string());
            Command::LoadPatch { path: absolute(&file) }
        }
        Action::Combines { connection, how } => {
            let connection = show::connection_named(&patch, &connection)?;
            // Through a modulation, what combines is the connection into the input.
            let connection = show::through(&patch, connection).map_or(connection, |t| t.out.id);
            Command::SetCombines {
                connection,
                combines: match how {
                    CombinesArg::Adds => protocol::Combines::Adds,
                    CombinesArg::Multiplies => protocol::Combines::Multiplies,
                },
            }
        }
        Action::Delay { connection, delayed } => {
            let connection = show::connection_named(&patch, &connection)?;
            Command::SetDelayed { connection, delayed: matches!(delayed, OnOff::On) }
        }
        Action::Voicing { module: name, voicing } => Command::SetVoicing {
            module: module(&name)?.id,
            voicing: match voicing {
                VoicingArg::PerVoice => protocol::Voicing::PerVoice,
                VoicingArg::Global => protocol::Voicing::Global,
                VoicingArg::Follow => protocol::Voicing::Follow,
            },
        },
        // How the notes become voices is the patch's note's settings (docs/ideas.md, section
        // 2.6); the times are typed in seconds and kept in milliseconds.
        Action::Voices { voices } => note_setting(
            &patch,
            "polyphony",
            &if voices == 1 { "1 voice".to_string() } else { format!("{voices} voices") },
        )?,
        Action::Mono { how } => note_setting(
            &patch,
            "polyphony",
            match how {
                MonoArg::Glide => "mono with glide",
                MonoArg::Retrigger => "mono retriggering",
            },
        )?,
        Action::Glide { by, amount: text } => match by {
            GlideByArg::Time | GlideByArg::Rate => {
                let (by, setting) =
                    if matches!(by, GlideByArg::Time) { ("time", "glide time") } else { ("rate", "glide rate") };
                text.parse::<f64>().map_err(|_| format!("\"{text}\" is not a number"))?;
                session.apply(note_setting(&patch, "glide by", by)?)?;
                note_setting(&session.patch(), setting, &text)?
            }
            GlideByArg::Halfway => note_setting(&patch, "glide halfway", &text)?,
            GlideByArg::Always => note_setting(&patch, "glide always", &text)?,
        },
        Action::Held { held } => note_setting(&patch, "notes held", held.trim())?,
        Action::ReleaseHold { seconds } => note_setting(&patch, "release hold", &(seconds * 1000.0).to_string())?,
        Action::OldNotes { old_notes } => note_setting(
            &patch,
            "old notes",
            match old_notes {
                OldNotesArg::RingOut => "ring out",
                OldNotesArg::FadeOut => "fade out",
            },
        )?,
        Action::Spares { spares } => note_setting(&patch, "spares", &spares.to_string())?,
        Action::FadeTime { seconds } => note_setting(&patch, "fade time", &(seconds * 1000.0).to_string())?,
        Action::VelocityAdd { add } => Command::SetVelocityAdd { add },
        Action::SmartGlide { mode, window } => {
            if let Some(window) = window {
                session.apply(note_setting(&patch, "chord window", &(window * 1000.0).to_string())?)?;
            }
            note_setting(
                &session.patch(),
                "smart glide",
                match mode {
                    SmartGlideArg::Off => "off",
                    SmartGlideArg::Retarget => "retargeting",
                    SmartGlideArg::Nearest => "nearest",
                    SmartGlideArg::FromLast => "from the last note",
                },
            )?
        }
        _ => unreachable!("only edits come here"),
    };
    let before: Vec<u32> = patch.modules.iter().map(|m| m.id).collect();
    let (made, said) = session.apply_saying(command)?;
    if let Some(name) = naming {
        let after = session.patch();
        let modulation = after
            .modules
            .iter()
            .find(|m| m.modulation && !before.contains(&m.id))
            .map(|m| m.id)
            .ok_or("the connection is made straight, by no modulation, so there is nothing to name")?;
        session.apply(Command::Rename { module: modulation, name })?;
    }
    if let (Some(made), Some(name)) = (made, calling) {
        session.apply(Command::Rename { module: made, name })?;
    }
    if let Some(made) = made.filter(|_| !quiet()) {
        let patch = session.patch();
        if let Some(module) = show::module_by_id(&patch, made) {
            println!("Made \"{}\".", module.name);
        }
    }
    if !quiet() {
        for line in said {
            println!("{line}");
        }
        if let Some((id, name)) = &table_of {
            table::say_now(session, *id, name)?;
        }
        if let Some(file) = &loaded {
            println!("Loaded {file}.");
        }
    }
    Ok(table_of.is_some() || loaded.is_some())
}

/// Whether an edit keeps what it would say to itself: a tutorial's replay prints its own report
/// alone.
pub(crate) static QUIET: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

pub(crate) fn quiet() -> bool {
    QUIET.load(std::sync::atomic::Ordering::Relaxed)
}

/// A path as the plugin, running elsewhere, can find it.
pub(crate) fn absolute(file: &Path) -> String {
    std::path::absolute(file).unwrap_or_else(|_| file.to_path_buf()).to_string_lossy().into_owned()
}

fn output_end(patch: &Patch, module: &str, output: &str) -> Result<End, String> {
    let module = show::find_module(patch, module)?;
    Ok(End { module: module.id, port: show::find_output(module, output)? })
}

/// Where a place on the command line is, in the patch.
fn place_of(patch: &Patch, place: PlaceArg) -> Result<Place, String> {
    Ok(match place {
        PlaceArg::Between { connection } => {
            show::find_connection(patch, connection)?;
            Place::Between { connection }
        }
        PlaceArg::Before { module, input } => {
            let end = input_end(patch, &module, &input)?;
            Place::Before { module: end.module, port: end.port }
        }
        PlaceArg::Leaving { module, output } => {
            let end = output_end(patch, &module, &output)?;
            Place::Leaving { module: end.module, port: end.port }
        }
        PlaceArg::Beside { module } => Place::Beside { module: show::find_module(patch, &module)?.id },
        PlaceArg::Free => Place::Free,
        PlaceArg::Meta { module } => Place::Meta { module: show::find_module(patch, &module)?.id },
    })
}

/// The rest a player gives an input: a number, or where the input is a choice, an option by its
/// name or its number.
fn rest_value(input: &calmsynth_protocol::Input, value: &str) -> Result<f32, String> {
    let value = value.trim();
    if let Some(chosen) = input.options.iter().position(|option| option.eq_ignore_ascii_case(value)) {
        return Ok(chosen as f32);
    }
    value.parse::<f32>().map_err(|_| {
        if input.options.is_empty() {
            format!("\"{value}\" is not a number")
        } else {
            format!("\"{value}\" is not one of {}, nor a number", input.options.join(", "))
        }
    })
}

fn input_end(patch: &Patch, module: &str, input: &str) -> Result<End, String> {
    let module = show::find_module(patch, module)?;
    Ok(End { module: module.id, port: show::find_input(module, input)? })
}

/// A kind's key, from its key or its title, whatever the case.
pub(crate) fn kind_key(name: &str) -> Result<String, String> {
    let name = name.trim();
    calmsynth_engine::kinds::entry(name)
        .map(|entry| entry.key().to_string())
        .or_else(|| {
            calmsynth_editing::catalogue()
                .into_iter()
                .find(|entry| entry.key().eq_ignore_ascii_case(name) || entry.title().eq_ignore_ascii_case(name))
                .map(|entry| entry.key().to_string())
        })
        .ok_or_else(|| format!("there is no kind called \"{name}\"; `calmsynth kinds` lists them"))
}

/// A change to one of the patch's own note's settings, by name, its value typed: how the notes
/// become voices is the note's (docs/ideas.md, section 2.6).
fn note_setting(patch: &protocol::Patch, name: &str, value: &str) -> Result<Command, String> {
    let note = patch
        .modules
        .iter()
        .find(|module| module.kind == "note")
        .ok_or("the patch has no note, whose settings say how its notes become voices")?;
    let found = note
        .settings
        .iter()
        .find(|setting| setting.name == name)
        .ok_or_else(|| format!("the note has no setting called \"{name}\""))?;
    Ok(Command::SetSetting { module: note.id, setting: name.to_string(), value: setting_change(&found.value, value)? })
}

fn setting_change(value: &SettingValue, text: &str) -> Result<SettingChange, String> {
    let text = text.trim();
    match value {
        SettingValue::Number { .. } => {
            Ok(SettingChange::Number { value: text.parse().map_err(|_| format!("\"{text}\" is not a number"))? })
        }
        SettingValue::Whole { .. } => {
            Ok(SettingChange::Whole { value: text.parse().map_err(|_| format!("\"{text}\" is not a whole number"))? })
        }
        SettingValue::Choice { options, .. } => options
            .iter()
            .position(|option| option.eq_ignore_ascii_case(text))
            .map(|chosen| SettingChange::Choice { chosen: chosen as u32 })
            .ok_or_else(|| format!("\"{text}\" is not one of {}", options.join(", "))),
        SettingValue::Switch { .. } => match text.to_ascii_lowercase().as_str() {
            "on" | "true" | "yes" | "1" => Ok(SettingChange::Switch { on: true }),
            "off" | "false" | "no" | "0" => Ok(SettingChange::Switch { on: false }),
            _ => Err(format!("\"{text}\" is not on or off")),
        },
        SettingValue::Key { .. } => calmsynth_dsp::pitch::key_from_name(text)
            .map(|key| SettingChange::Whole { value: i64::from(key) })
            .ok_or_else(|| {
                format!(
                    "\"{text}\" is not a key: a note and octave, as C4, C#4, or Db4, with middle C C4, or a MIDI number"
                )
            }),
        SettingValue::Table { .. } => {
            Err("a wavetable is loaded with `wavetable`, and made and changed with `table`".into())
        }
        SettingValue::Sample { .. } => Err("a sample is loaded with `sample`".into()),
        SettingValue::Formula { .. } => Ok(SettingChange::Formula { text: text.to_string() }),
        SettingValue::Text { .. } => Ok(SettingChange::Text { text: text.to_string() }),
        // Lines are separated by semicolons, or by \n written out; the files its `#! use`
        // lines name are read from the library folder, CALMSYNTH_CODE_FOLDER, where it is set.
        SettingValue::Code { .. } => {
            let text = text.replace("\\n", "\n");
            Ok(SettingChange::Code { library: code_library(&text), text })
        }
    }
}

/// The library folder, which `#! use` reads files from after a .ccm file's own folder:
/// CALMSYNTH_CODE_FOLDER, where it is set.
pub(crate) fn code_folder() -> Option<std::path::PathBuf> {
    std::env::var_os("CALMSYNTH_CODE_FOLDER").map(std::path::PathBuf::from)
}

/// The library files code uses, read from [`code_folder`]; none where it is not set.
pub(crate) fn code_library(text: &str) -> Vec<calmsynth_protocol::CodeFile> {
    code_folder().map_or_else(Vec::new, |folder| {
        calmsynth_patchfile::read_library(text, &[&folder])
            .into_iter()
            .map(|(name, text)| calmsynth_protocol::CodeFile { name, text })
            .collect()
    })
}

/// Whether an entry has every one of `tags`, letter case aside: all where none are asked for.
fn has_tags(entry: &calmsynth_engine::kinds::Entry, tags: &[String]) -> bool {
    tags.iter().all(|wanted| entry.tags().iter().any(|tag| tag.eq_ignore_ascii_case(wanted)))
}

fn kinds(tags: &[String], describe: bool) {
    for entry in calmsynth_editing::catalogue().iter().filter(|entry| has_tags(entry, tags)) {
        println!("{}: {}; {}", entry.key(), entry.title(), entry.tags().join(", "));
        if describe {
            println!("{}: {}", entry.key(), entry.description());
        }
    }
}

/// The tags of the kinds with every one of `tags`, but those, alphabetical: each with how many
/// of the kinds have it, and what it means.
fn kind_tags(tags: &[String]) {
    let entries: Vec<_> = calmsynth_editing::catalogue().into_iter().filter(|entry| has_tags(entry, tags)).collect();
    for tag in &calmsynth_editing::hello_catalogue().1 {
        let count = entries.iter().filter(|entry| entry.tags().contains(&tag.name.as_str())).count();
        if count > 0 && !tags.iter().any(|asked| asked.eq_ignore_ascii_case(&tag.name)) {
            println!("{} ({count}): {}", tag.name, tag.description);
        }
    }
}

/// Every kind as a new one of it stands, made alone in a patch and read as the controller is
/// sent it, so that what is printed is what the player hears on Alt+Space.
fn kinds_json(tags: &[String]) -> Result<(), String> {
    let mut kinds = Vec::new();
    for entry in calmsynth_editing::catalogue() {
        if !has_tags(&entry, tags) {
            continue;
        }
        let mut document = calmsynth_engine::Document::new();
        document.add_named(entry.make(), entry.key().to_string());
        let patch = calmsynth_editing::patch_message(&document, None, 0, 0).patch;
        let mut module = patch
            .modules
            .into_iter()
            .find(|m| m.name == entry.key())
            .ok_or_else(|| format!("{} was made but not found", entry.key()))?;
        // A part labelled by a setting is described as it is under any setting, not as the
        // default labels it: Twist's harmonics, not its detune.
        for input in module.inputs.iter_mut().filter(|input| !input.label.is_empty()) {
            input.description =
                calmsynth_engine::about::part(&module.kind, calmsynth_engine::about::Part::Input, &input.name)
                    .unwrap_or_default()
                    .to_string();
            input.label.clear();
        }
        // A shortcut is its kind with some settings chosen; the manual describes the kind once.
        let kind = match &entry {
            calmsynth_engine::kinds::Entry::Kind(kind) => *kind,
            calmsynth_engine::kinds::Entry::Shortcut(shortcut) => shortcut.kind(),
        };
        kinds.push(serde_json::json!({
            "key": entry.key(),
            "shortcut_of": matches!(entry, calmsynth_engine::kinds::Entry::Shortcut(_)).then_some(kind.key),
            "kind_title": calmsynth_engine::kinds::Entry::Kind(kind).title(),
            "about": calmsynth_engine::kinds::description_of(kind.key),
            "title": entry.title(),
            "tags": entry.tags(),
            "description": entry.description(),
            "kind": module.kind,
            "voicing": module.voicing,
            "voicing_fixed": module.voicing_fixed,
            "inputs": module.inputs,
            "outputs": module.outputs,
            "settings": module.settings,
        }));
    }
    println!("{}", serde_json::to_string_pretty(&kinds).map_err(|e| e.to_string())?);
    Ok(())
}

fn describe(patch: &Patch, module: &str, part: Option<&str>) -> Result<(), String> {
    let module = show::find_module(patch, module)?;
    let parts = module
        .inputs
        .iter()
        .map(|i| ("input", &i.name, &i.description))
        .chain(module.outputs.iter().map(|o| ("output", &o.name, &o.description)))
        .chain(module.settings.iter().map(|s| ("setting", &s.name, &s.description)));
    match part {
        None => {
            println!("\"{}\", {}: {}", module.name, module.kind, module.description);
            for (which, name, description) in parts {
                if !description.is_empty() {
                    println!("{which} {name}: {description}");
                }
            }
        }
        Some(part) => {
            let (which, name, description) = parts
                .clone()
                .find(|(_, name, _)| name.eq_ignore_ascii_case(part.trim()))
                .ok_or_else(|| format!("\"{}\" has no part called \"{part}\"", module.name))?;
            if description.is_empty() {
                println!("{which} {name}: not yet described");
            } else {
                println!("{which} {name}: {description}");
            }
        }
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_choice_is_every_option_or_those_named() {
        let patch = calmsynth_editing::patch_message(&calmsynth_editing::saw_patch(), None, 0, 0).patch;
        let all = fit_choice(&patch, "waves1 shape").unwrap();
        let words: Vec<&str> = all.options.iter().map(|o| o.0.as_str()).collect();
        assert_eq!(words, ["sine", "triangle", "saw", "square"]);
        let some = fit_choice(&patch, "waves1 shape=saw, square").unwrap();
        assert_eq!(some.options.len(), 2);
        assert!(fit_choice(&patch, "waves1 shape=kazoo").is_err());
        assert!(fit_choice(&patch, "waves1 nothing").is_err());
    }

    #[test]
    fn nothing_changed_is_said_only_where_nothing_else_was() {
        let lines = vec!["was: a".to_string(), "now: b".to_string()];
        assert_eq!(changes_said(Vec::new(), false), ["Nothing changed."]);
        // A table loaded under the name of the one before it changes no line of the patch.
        assert!(changes_said(Vec::new(), true).is_empty());
        assert_eq!(changes_said(lines.clone(), false), lines);
        assert_eq!(changes_said(lines.clone(), true), lines);
    }

    #[test]
    fn an_import_built_from_its_steps_is_the_patch_its_batch_makes() {
        use calmsynth_steps::Step;
        let s = |text: &str| text.to_string();
        let steps = vec![
            Step::Name(s("Built")),
            Step::Author(s("Someone (from Serum)")),
            Step::Remove(s("waves1")),
            Step::Insert { kind: s("va"), name: s("Osc A") },
            Step::Voicing { module: s("Osc A"), per_voice: true },
            Step::Insert { kind: s("filter"), name: s("Filter") },
            Step::Set { module: s("Osc A"), input: s("pitch"), value: -3.1 },
            Step::Setting { module: s("Osc A"), setting: s("shape"), value: s("saw") },
            Step::Setting { module: s("note"), setting: s("bend range"), value: s("12") },
            Step::Connect { from: s("Osc A"), output: s("audio"), to: s("Filter"), input: s("audio") },
            Step::Connect { from: s("Filter"), output: s("audio"), to: s("voice sum"), input: s("audio") },
            Step::Insert { kind: s("macro"), name: s("Macro 1") },
            Step::Modulate {
                from: s("Macro 1"),
                output: s("value"),
                to: s("Filter"),
                input: s("cutoff"),
                minimum: 0.0,
                maximum: 2000.5,
                name: s("slot 1"),
            },
            Step::Combines { modulation: s("slot 1"), multiplies: true },
            Step::Insert { kind: s("supertap"), name: s("Delay") },
            Step::Disconnect { from: s("voice sum"), to: s("master") },
            Step::Connect { from: s("voice sum"), output: s("audio"), to: s("Delay"), input: s("audio") },
            Step::Connect { from: s("Delay"), output: s("audio"), to: s("master"), input: s("audio") },
            Step::Mono { glide: true },
            Step::GlideTime(0.0123),
            Step::GlideHalfway(0.0312),
            Step::GlideAlways,
            Step::GlideFromLast,
            Step::Mute(s("Osc A")),
            Step::Bypass(s("Delay")),
        ];
        let folder = std::env::temp_dir().join(format!("calmsynth-steps-{}", std::process::id()));
        std::fs::create_dir_all(&folder).unwrap();
        let mut built = FileSession::new(&folder.join("built.calmsynth"), calmsynth_editing::saw_patch());
        build(&mut built, &steps).unwrap();
        let batch = folder.join("batch.txt");
        std::fs::write(&batch, steps.iter().map(Step::line).collect::<Vec<_>>().join("\n")).unwrap();
        let mut read = FileSession::new(&folder.join("read.calmsynth"), calmsynth_editing::saw_patch());
        on_session(&mut read, Action::Batch { file: batch }).unwrap();
        assert_eq!(built.text(), read.text());
        let _ = std::fs::remove_dir_all(&folder);
    }

    /// The Surge import's steps too, flows, renames, and all: each of the surge crate's test
    /// presets built straight is the patch its batch makes.
    #[test]
    fn a_surge_import_built_from_its_steps_is_the_patch_its_batch_makes() {
        let data = Path::new(env!("CARGO_MANIFEST_DIR")).join("../surge/tests/data");
        let folder = std::env::temp_dir().join(format!("calmsynth-surge-steps-{}", std::process::id()));
        std::fs::create_dir_all(&folder).unwrap();
        let mut presets: Vec<_> = std::fs::read_dir(&data).unwrap().flatten().map(|e| e.path()).collect();
        presets.sort();
        assert_eq!(presets.len(), 7);
        for preset in presets {
            let patch = calmsynth_surge::patch::Patch::read(&std::fs::read(&preset).unwrap(), true).unwrap();
            let places = calmsynth_surge::import::Places::usual(folder.join("scratch"));
            let made = calmsynth_surge::import::import(&patch, &places);
            let mut built = FileSession::new(&folder.join("built.calmsynth"), calmsynth_editing::saw_patch());
            build(&mut built, &made.steps).unwrap_or_else(|e| panic!("{}: {e}", preset.display()));
            let batch = folder.join("batch.txt");
            std::fs::write(&batch, made.batch.join("\n")).unwrap();
            let mut read = FileSession::new(&folder.join("read.calmsynth"), calmsynth_editing::saw_patch());
            on_session(&mut read, Action::Batch { file: batch })
                .unwrap_or_else(|e| panic!("{}: {e}", preset.display()));
            assert_eq!(built.text(), read.text(), "{}", preset.display());
        }
        let _ = std::fs::remove_dir_all(&folder);
    }

    #[test]
    fn a_batch_is_read_without_the_byte_order_mark_powershell_pipes() {
        let lines = batch_lines("\u{feff}rename waves1 osc\n# a comment\n\nshow").unwrap();
        assert_eq!(lines.len(), 2);
        assert_eq!((lines[0].0, lines[0].1.as_str()), (1, "rename waves1 osc"));
        assert_eq!(lines[1].0, 4);
        let refused = batch_lines("rename waves1 osc\nnot-a-command").map(|_| ()).unwrap_err();
        assert!(refused.starts_with("line 2:"), "{refused}");
    }

    #[test]
    fn a_batch_refused_partway_leaves_the_patch_as_it_was() {
        let path = std::env::temp_dir().join(format!("calmsynth-batch-test-{}.calmsynth", std::process::id()));
        let mut session = FileSession::new(&path, calmsynth_editing::saw_patch());
        session.finish().unwrap();
        let written = std::fs::read_to_string(&path).unwrap();
        let before = show::lines(&session.patch(), None);
        let edits = path.with_extension("txt");
        std::fs::write(&edits, "rename waves1 osc\nset osc pitch 12\nrename nothing other\n").unwrap();
        let refused = on_session(&mut session, Action::Batch { file: edits.clone() }).unwrap_err();
        assert!(refused.starts_with("line 3: rename nothing other:"), "{refused}");
        assert!(refused.ends_with("The patch is as it was before the batch."), "{refused}");
        assert_eq!(show::lines(&session.patch(), None), before);
        assert_eq!(std::fs::read_to_string(&path).unwrap(), written);
        let _ = std::fs::remove_file(&path);
        let _ = std::fs::remove_file(&edits);
    }

    #[test]
    fn a_migrated_patch_keeps_its_author() {
        let text = r#"{
  "calmsynth": 1,
  "name": "lead",
  "author": "Someone Else (Elsewhere)",
  "author_tag": "SE",
  "voices": 16,
  "glide": { "by": "time", "time": 0.1, "rate": 24.0 },
  "modules": [
    { "kind": "output", "name": "output", "voicing": "global", "settings": {}, "rests": {} }
  ],
  "connections": [],
  "tables": []
}"#;
        let path = std::env::temp_dir().join(format!("calmsynth-migrate-test-{}.calmsynth", std::process::id()));
        let mut kept = path.as_os_str().to_owned();
        kept.push(".before");
        let _ = std::fs::remove_file(&kept);
        std::fs::write(&path, text).unwrap();
        assert!(migrate_file(&path).unwrap().is_some());
        let saved = calmsynth_patchfile::from_text(&std::fs::read_to_string(&path).unwrap()).unwrap();
        assert_eq!(saved.calmsynth, calmsynth_patchfile::FORMAT);
        assert_eq!(saved.author.as_deref(), Some("Someone Else (Elsewhere)"));
        assert_eq!(saved.author_tag.as_deref(), Some("SE"));
        let _ = std::fs::remove_file(&path);
        let _ = std::fs::remove_file(&kept);
    }
}
