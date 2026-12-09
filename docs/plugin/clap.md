# The CLAP plugin

The crate calmsynth-plugin, in plugin/, is the engine as a CLAP instrument, built with clack (github.com/prokopyl/clack, from git at a fixed revision; plugin/Cargo.toml has it). It has one stereo output, stereo inputs (the main input, three sidechains, and in the instrument channels 1 and 2 ahead of them, section 3.1), and one note input that takes CLAP notes and MIDI.

The file holds two plugins, one code (`Factory`, Rory, 6 November 2026): the instrument, ID "com.calmcomputers.calmsynth", "CalmSynth", features instrument, synthesizer, stereo; and the effect, ID "com.calmcomputers.calmsynth.effect", "CalmSynth Effect", features audio effect, stereo, so that a host which keeps instruments off its effect chains lists it among effects. They differ only in their descriptors and the patch a new one starts with (section 1.3). A host keeps an instance's state under the ID it was made as, so a project's instrument does not reopen as the effect; a patch file loads into either.

Its interface is not a plugin window: the plugin talks to the controller over a socket (docs/plugin/protocol.md), because every host has its own focus quirks inside plugin windows, and a window of our own has none.

The files:

* plugin/src/lib.rs: the plugin, its threads, the host's events, state, latency, and the thread pool.
* plugin/src/params.rs: the host's parameters, the macros and the slot pool.
* plugin/src/editing.rs: the editing side, which holds the patch, makes plans, carries out requests, and keeps table undo.
* plugin/src/link.rs: the thread that talks to the controller.
* plugin/src/playing.rs: keys a client of the controller plays.
* plugin/src/patch.rs: the patch a new instance starts with: the player's init patch, or calmsynth_editing::default_patch; for the effect, calmsynth_editing::effect_patch.

## 1. The starting patch

A new instance plays the player's init patch, where one is set, and otherwise the default patch.

The default patch is the barest there is: the note, WT1, a wavetable oscillator playing its one-frame sine and following the keyboard, straight into the voice sum, and the master output. A sine is what a sound is most often begun from, and a wavetable is what is most often drawn on. There is no envelope, so a note sounds while its key is held and for at most one chunk after. The voice sum's amplitude rests at 0.25, so four notes together never pass full scale, where REAPER mutes a track. The command line's `new` makes this patch, never the init patch, so that a patch built there is built the same on every machine; the tests, the fitter's checks, and the Serum import start from a VA saw instead (calmsynth_editing::saw_patch), which the import's steps begin by removing.

### 1.1. The init patch

The init patch is a patch file at %LOCALAPPDATA%\CalmSynth\init.calmsynth (`protocol::init_patch_path`), beside the socket, so every instance on the machine shares it. `set_init_patch` writes the patch there as `save_patch` writes a file, with its author and where it has its macros, but without the instance's name, which initializing keeps; `reset_init_patch` deletes it. A new instance reads it when first activated, unless the host has given it a saved state, which replaces it as before; its macros go where it had them. `initialize` loads it as `load_patch` loads a file. Where the file is there but cannot be read, the default patch is played: a new instance writes why to the log, as nobody is there to hear it, and `initialize` says "Error while loading init patch; using default wavetable sine instead."

### 1.2. Unsaved

`Editing::saved_revision` is the revision at which the patch was last saved to a file, set as the init patch, opened, imported, initialized, or loaded by the host; the patch message's `unsaved` is whether the revision has moved since, which the controller's Initialize asks about. Renaming the instance and its velocity add, which initializing keeps, move the revision without making a saved patch unsaved. A change of rate rebuilds the editing side and keeps whether the patch was unsaved.

### 1.3. The effect

A new effect starts from the host's main input straight into the output, after the voice sum, which feeds the output too with nothing yet in it, so the tree shows the input after the voices (`calmsynth_editing::effect_patch`, Rory, 6 November 2026), with the note and MIDI notes as every patch has them; what comes in goes out as it came, keys or none. It does not read the init patch, which is an instrument's. Initialize in an effect still loads the init patch (docs/engine/host-input.md, section 7).

## 2. Threads

clack divides the plugin into three parts, and each thread touches its own.

* **Instance** (shared by every thread): the link's shared state, each macro's value as an atomic, the velocity add as an atomic, the host's thread pool and latency extensions, and the job the host's pool is running.
* **MainThread**: activation, parameters, state, latency, the audio and note ports, and the handle of the link's thread.
* **Processor** (the audio thread): the audio thread's end of a preview's queue (section 9.1), the engine, the queues to and from the editing side, the queue of probe readings, the queue of keys a client plays, and the queue of values the host set.

The editing side (struct Editing: the document, the planner, the revision count, the instance's name, the author, and table undo) sits behind a mutex that the main thread and the link take and the audio thread never does. New plans and rests reach the audio thread through a lock-free queue (rtrb, 256 entries, `ToAudio::Plan` or `ToAudio::Rest`); old plans go back through another (64 entries) to be dropped off the audio thread. If the return queue is ever full, the old plan is leaked rather than freed on the audio thread.

A rest set by the controller builds no plan: it goes to the audio thread in the same queue as plans, so a plan carries every rest set before it and a rest set after reaches the audio thread after it. The engine moves it there in 5 ms (docs/engine/state.md has the ramp).

The link, a thread of the plugin's own (section 8), starts at the first activation, so a host that only scans the plugin never starts it. It is joined when the main thread's side is dropped.

## 3. Processing a block

Each block, on the audio thread:

1. Denormals are flushed (FTZ and DAZ set in MXCSR for the block, restored after).
2. Plans and rests waiting in the queue are taken up in order. A rest the controller set that has a host slot is told to the host as a parameter event at sample 0.
3. A macro set off the audio thread since the last block becomes an event at sample 0, and so does the host's tempo, from the block's transport, where it has one and it changed (docs/engine/tempo.md); and, every block, where the host's song is, where its transport has a timeline in beats (`position_of`; `Transport` in engine/src/module.rs). A transport event within a block brings its tempo, not its position.
4. The host's events: note on and off by CLAP or by MIDI (status 0x90 with velocity above 0 presses, 0x80 or 0x90 at 0 releases); every MIDI controller (0xB0) with its channel, controller 64 also the sustain pedal (down from 64); the pitch wheel (0xE0, its two bytes fine then coarse, 8192 the middle, -1 and 1 both reached: `bend_of`); channel pressure (0xD0) and poly aftertouch (0xA0); CLAP's pressure expression on a note whose key it names; parameter values; and a transport event's tempo where it changed. A note's MIDI channel is not kept (docs/engine/voices.md, section 9). A note for "every key" (CLAP's wildcard) is ignored. The velocity add (section 7) is applied to every note-on.
5. Keys a client plays are scheduled (section 9). Everything is sorted by sample; at most 1024 events a block, more dropped.
6. What the host sent on each input port is copied out of its buffers (section 3.1), and the loudest sample of each counted for the instance's info.
7. The engine runs, with the input, on the host's thread pool where there is one and the plan has more than one shard (section 5), otherwise on the audio thread.
8. Probe readings go into a queue of 1024 for the link; more are dropped. Modules the engine found unsound (docs/engine/state.md, section 7) go into a queue of 64 for the link, which has the editing side build them anew with the rings at their ports; with the queue full they are told of again in a second.
9. Any sample that is not finite is replaced by 0, for the host's sake.
10. The block is counted for the instance's info (section 10).

### 3.1. The inputs

Stereo input ports in a fixed layout (Rory, 6 and 7 November 2026): what reaches each is the host's choice, by REAPER's pins, and CLAP gives the plugin no reliable word of which are routed, so what arrives is measured instead. The instrument has five: "Channels 1 and 2" (ID 5), then "Input" (ID 1), and "Sidechain 1" to "Sidechain 3" (IDs 2 to 4), none of them `IS_MAIN`, as CLAP has the main port first. REAPER lays ports over a track's channels in order, so its main input is channels 3 and 4: REAPER plays a track's channels through an instrument as well as into it, and audio on channels 1 and 2 would be heard dry on top of the output (docs/engine/host-input.md, section 1). The effect has four, "Input" (`IS_MAIN`, ID 1) and the sidechains, its output replacing its input; its main input is the engine's channels 1 and 2 too (`input_ports`). Each block their channels are copied into the engine's, the port's own (`InputPort::engine`), in room made at activation for the largest block (`Processor::input`), so that the output may be written while they are read; a channel the host does not give, or a block past the room, is silence. The engine hears them as the host input module's ports (docs/engine/host-input.md).

Two stereo output ports: "Output" (`IS_MAIN`, ID 0), and "Level tone" (ID 1), silent unless the controller's safety dialog puts the level tone there (docs/engine/safety.md, section 4); REAPER leaves it unheard until its channels are routed.

## 4. Host parameters

The host's parameters are every macro and a pool of slots for the patch's rests and settings: 1024 + 1024 parameters declared, nearly all hidden at any moment.

### 4.1. Why a pool

CLAP lets a parameter's name and hidden flag change while the plugin runs (an info rescan), but changing the count or a range needs a full rescan while the plugin is deactivated, which cuts every note. So the pool is declared whole, every slot runs from 0 to 1, and a slot is hidden until a part takes it. An edit that gives a part a slot or takes one away is an info rescan and never a restart.

Showing all 1024 macros as visible parameters makes REAPER build a control for each, which made the FX window unusable with NVDA; hidden parameters get no control.

### 4.2. Macros

There are 1024 macros (engine MACROS). Each keeps the CLAP ID NIH-plug gave it, a 31-bit hash of "macro1" onwards (`macro_id`), so automation drawn under the older NIH-plug build still lands on them; a test holds Macro 11's ID to the one clap-validator printed. A macro is hidden until a macro module reads it, and is then named after the first module that reads it ("Timbre"). Its parameter runs from 0 to 1 whatever that module's range; its text is what the module gives out, to three decimals, so -1 to 1 for a macro whose range says, and text typed in is read the same way. Its default is 0, or 0.5 for -1 to 1, which the host takes up at its next full rescan, as CLAP allows a default to change only then; a range changed moves the macro there itself (engine/src/modules/modulators/host_macro.rs), and the text is rescanned at once.

Each macro's value is an atomic in `Params::macros`. The controller sets one by `set_macro`, and a range changed moves one (`Params::move_macro`): the audio thread tells the host of it at the next block, as a parameter value event at sample 0, as it does a rest the controller set where a slot has it, and the host's display is asked to rescan its values. The link tells the controller of every macro that moved, by the host or itself (`macros`, PROTOCOL.md). A patch file opened moves every macro it keeps so, and a patch saved to a file keeps each macro a module reads where the host has it (docs/files/patchfile.md, section 1).

A macro the host sets while processing reaches the engine at its sample. One set off the audio thread is taken up at the start of the next block.

### 4.3. Slots

Slot IDs start at 0x4000_0000, above every macro ID (a test holds that no macro ID is a slot's). What takes a slot (params.rs, `wanted`):

* every rest of an input in use that is not for sound;
* every setting that is a number, a whole number, a choice, a switch, or a key;
* a wavetable oscillator's table and a sampler's sample, where the controller has sent the folder they are chosen from (section 4.5).

Inputs for sound, and tables and samples with no folder, take none.

Within a flow nothing takes a slot but the controls of a flow no flow holds, each its outside input, named "<flow> <label>", a choice's by its options; a flow's and a control's own settings take none anywhere (docs/engine/flows.md, section 5).

A slot is named "<module> <part>", "ladder1 cutoff". Its 0 to 1 maps linearly onto the part's automation range, in the part's own units. For an input, `Input::automation_range` (engine/src/module.rs): the range the input declares, else by unit:

    Hz           0 to 20000
    seconds      0 to 10
    milliseconds 0 to 100
    semitones    -48 to 48
    dB           -60 to 24
    cycles       0 to 1
    plain number -1 to 1 where the input takes its signal straight,
                 0 to 2 where it usually multiplies, 0 to 1 where it adds

A modulation's minimum and maximum take the range of the input its output moves. For a setting: a number by its unit (Hz 0 to 20000, seconds 0 to 10, semitones -48 to 48, otherwise 0 to 2); a whole number its least to most; a choice its options; a switch 0 or 1; a key 0 to 127. A rest set by hand beyond the range is kept; only the lane cannot reach it. The mapping is linear even for hertz, because "a lane at 0.5 is 10 kHz" is a number a player can reason with. The exception is an input with a lane of its own (`Input::lane`, engine/src/module.rs): an Airwindows effect of the library, whose slot runs along the plugin's own knob (Rory, 10 November 2026), so a lane draws as it would on the plugin, a choice changes where Chris's switch does (Distortion's mode is floor(knob times 4.999)), and a lane drawn while the parameter was the knob, before format 11, means what it did. CLAP has no way to tell a host of a curve: a parameter has a minimum, a maximum, stepped and enum flags, and its text, and the host draws in that value. As every slot runs from 0 to 1 and the plugin turns it into units, the curve is the plugin's to choose; the host shows the units by the slot's text. A modulation's minimum and maximum move in straight lines over the input's units, being offsets. No slot is flagged stepped, as that flag cannot change without a restart; a choice or switch rounds.

The text the host shows is the value in its units, "1000 Hz", "low pass 24 dB", "C 4" (decimals by size: none from 100, one from 10, two from 1, four below), and text typed in the host is read back the same way, with or without the unit.

After every edit the table is reconciled with the patch (`Params::reconcile`): a part gone frees its slot; a new part takes the next free slot after the last one given, round the pool, so a freed slot is not reused until the pool has gone round and a lane drawn on it is not quietly given to a stranger; a renamed module renames its slots. The link then asks the host for a callback on the main thread (`request_callback`, `on_main_thread`), which asks for an info rescan, and a values rescan where values moved other than by the host.

### 4.4. Values from the host

A value the host sets while processing goes into the engine at once where the slot is a rest, and into a queue (1024) for the link, which puts it into the patch at its next look, every 100 ms, whether or not a controller is connected. A rest changes the patch quietly: the controller is sent a `rests` message with each moved rest once at its last value, and the patch's revision does not move. A setting is an edit like any other, made through calmsynth-editing as the controller's `set_setting` is; a refusal is logged and the value put back; the revision moves and the controller gets the patch. A value set while not processing (the params flush on the main thread) goes into the patch directly, and from there to the audio thread.

### 4.5. Files from a folder

The controller sends its wavetable folder and sample folder (`set_folders`) when a plugin arrives and whenever either changes. The plugin lists the .wav and .wt files of the first and the .wav files of the second, by name, sorted without regard to case, once, when the folders come; a file added later is not offered until a folder changes or the plugin connects again. A table's or sample's slot then runs over the files: 0 is what the module has now, said by its name, and k is the kth file, said by its file name. The module's current table sits at the file whose stem is its name (a sample also at its full file name). Typed text is matched to a file name or stem. Moving the slot loads that file through the editing side, as the controller's `load_wavetable` and `load_sample` do, and the plugin reads the file itself, so only files the plugin can read are listed.

### 4.6. Order

REAPER lists hidden parameters too, so the order parameters are declared in is the order a player browses (`params::Entry`, `Table::order`): macros a module reads first, then the slots from 0, which parts take from the bottom up so the parameters in use sit at the top, then the unread macros last. CLAP lets the order change only by a full rescan while the plugin is deactivated, so:

* the order is set when the plugin is deactivated, with a full rescan where it changed;
* a macro module added or taken away asks the host for a restart (`request_restart`), which cuts the notes sounding; a macro renamed keeps its place and needs no restart;
* a state loaded while the plugin is inactive sets the order from the patch as saved, before the host reads the parameters.

### 4.7. Saved with the host's state

The slots are saved in the host's state by their modules' and parts' names (`SavedSlot`: slot number, module, rest or setting) and found again by name on load, so a project keeps its lanes. A slot saved under an older format's names is brought to the current names with `calmsynth_patchfile::input_now` and `module_now` (docs/files/patchfile.md, section 4). A patch opened from a file in the controller has new modules and takes new slots.

## 5. The host's thread pool

Every voice runs on the audio thread unless the environment variable CALMSYNTH_THREADS, a whole number from 1 to 64, asks for more tasks, and the host offers CLAP's thread pool (`tasks_wanted`). Split, each chunk's side-by-side phases each wait for the host's slowest thread, so a thread the system puts aside holds up the whole block: on the RMPx flow with 16 notes held, eight tasks took the median from 85 to 48 percent of a block and the 99th percentile from 157 to 2,116 (docs/engine/performance.md, section 5). A host runs other tracks on its threads besides. Without a pool everything runs on the audio thread.

Each phase of the plan that can run in parallel is handed to the pool: the audio thread puts the job where `PluginThreadPoolImpl::exec` finds it, calls `request_exec`, and withdraws the job once it returns. Each task flushes denormals for as long as it runs, since a host's pool threads may not, and a part of modes dying away otherwise costs a block in a hundred at ten times its usual cost. A host that refuses the request has the shards run in turn on the audio thread.

## 6. Latency

The plugin tells the host the patch's latency in samples, as CLAP requires: a latency change is announced while the plugin is being activated. The editing side keeps its latest plan's latency; where an edit or a loaded patch leaves it other than what the host was told at activation, the link asks the host to restart the plugin (`request_restart`, thread-safe, through a host handle kept for the link with a `'static` lifetime it stands in for). Activating, which keeps the patch, calls the host's `latency.changed` and answers `get` with the new value. The restart cuts notes sounding, as any activation does. REAPER lines the rest of the mix up from then.

## 7. The velocity add

What the instance adds to the velocity of every note its host plays, from -127 to 127 as MIDI counts velocity: for testing different velocities from a keyboard whose velocity cannot be set, such as REAPER's virtual one. It is an AtomicI32 in the link's shared state, set by the editing side on `set_velocity_add` and read by the audio thread once a block:

    velocity = clamp(velocity + add / 127, 0, 1)

applied to each CLAP note-on and each MIDI note-on. A note pressed stays pressed even at 0, so the whole range is reachable from any key. Keys a client plays with `play` are not changed, since their velocities are given by number. It is the instance's, not the patch's: carried in the patch message beside the instance's name, kept through a patch loaded, and saved in neither the patch file nor the host's state, so a project opens at 0. It is not a host parameter. The plugin's editing side handles the command itself; calmsynth-editing refuses it ("the velocity is added by the plugin, to the notes its host plays"), so on a patch file the command line refuses it.

## 8. The link

plugin/src/link.rs. A thread that connects to the controller's socket (`%LOCALAPPDATA%\CalmSynth\controller.sock`) with uds_windows, and tries again once a second while it cannot (also when a controller of another protocol refuses it at once). While connected it sends the hello (protocol, synth, version, instance name, the instance's name, and the catalogue of kinds), then the patch whenever its revision changes, `rests` when the host moved rests, probe readings, and `info` once a second; and it carries each request to the editing side and its reply back. It takes the editing lock only for as long as a request takes, and looks at the socket every 100 ms. Readings made while no controller listens are dropped.

A host with a controller of its own built in, as Music Editor has (Rory, 9 December 2026), says where its instances are to connect by the environment variable `CALMSYNTH_CONTROLLER`, the path of a socket, read as an instance is first activated; and what each is to call itself in its hello by `CALMSYNTH_INSTANCE`, read as the instance is made, so the host knows which tree is which track's. Such a host sets both, makes and activates the instance, and sets them again for the next. Without them an instance connects to the controller's socket under a name of its own making, as it always has. docs/controller/embedded.md has the controller's side.

Two kinds of request are made with the lock let go, so that the host's main thread never waits on them:

* a table edit that plays the patch or reads a file (`calmsynth_editing::is_slow`: resample, slice, load): the table is made from a copy of the patch, then only the table is put in, whatever else changed meanwhile;
* `render`: the patch is copied and played to a WAV file (docs/controller/dialogs.md, section 9); nothing in the patch changes and no plan goes to the audio thread.

Whether or not a controller is connected, every 100 ms the link puts values the host set into the patch, tells the host of changed parameters, and asks for a restart where the latency or the macro order needs one.

## 9. Keys played by a client

A client of the controller (the command line's `play`) sends keys with times. They reach the audio thread through a queue of 8192 (`playing::MOST_WAITING`); the audio thread schedules each by its own count of samples from the block it takes it up in, beside the host's notes. `stop_notes` forgets what waits and releases what is held. Keys played this way sound only while the host is running the plugin.

### 9.1. A file previewed

plugin/src/preview.rs (Rory, 1 December 2026). The controller's Open patch names the file under its cursor (`preview`; docs/controller/dialogs.md, section 7), and the instance plays one note of it beside its own sound.

The file's patch never runs on the audio thread. A thread of the preview's own, started at the first preview and joined when the main thread's side is dropped, does three things:

1. It reads the file: a patch file as it is, a Serum or Surge XT preset or DX7 sysex by the import, into a folder of its own in %TEMP%\calmsynth-preview that is removed once the patch is read.
2. It plays one key held for a second and a half and let go, at the instance's rate and the host's tempo, with the macros where the file has them, until the patch is silent or for four seconds after the key, the end faded (`calmsynth_render::notes::held_streamed`).
3. It puts each block into a queue of one second of sound as it is made, waiting where the queue is full.

The audio thread takes samples from the queue and adds them to the main output, times the preview's gain, after the patch's own sound is made and before the level tone; with the limiter on, the sum is held to full scale. It allocates nothing, takes no lock, and waits for nothing, so a preview costs a block the same however heavy the file's patch is.

Each preview has a number, and every sample in the queue carries its preview's. A new preview, or `stop_preview`, raises the number: the thread stops at its next block, or, in the middle of an import, which cannot be interrupted, when the import is done; and the audio thread passes over samples of any other number and lets what it was sounding die away over 3 ms. A preview begins once 2048 samples of it wait, or all of it where it is shorter, so that a patch slower to play than to hear does not stutter from its first block; where the queue runs dry after that, there is silence until more is made. A change of gain glides over 10 ms.

The cost of playing it elsewhere is that the note is a fixed length and not the player's to hold. A preview is heard only while the host runs the plugin, through the instance's own track.

## 10. What the instance tells the controller

Once a second, `info` (link::Running): the host's name and version, rate, largest block, latency, whether there is a thread pool and how many tasks, voices and voices sounding, memory, blocks since the last info, mean and worst load as a share of real time, every macro not at 0, the loudest sample the host sent on each input port (`inputs`, `Running::count_inputs`), and for the worst block, how long sound had been made when it began (`worst_after`, seconds from the first of the voices then sounding) and how many voices were sounding (`worst_sounding`); and the furthest behind it fell (`worst_debt`).

The debt is what can be heard of lateness. A driver holds some audio ahead of the sound card, so a block late by a little is covered, and the quick blocks after it make the time up; only lateness that piles up past what the driver holds is a dropout. Each block adds the time it took and takes away the time it sounds for, and the debt never goes below 0, kept in nanoseconds by the audio thread alone (`Running::count_block`). A block of 150 percent followed by blocks of 13 percent is half a block behind and paid off by the next; a patch too heavy for the machine adds every block. Played live in REAPER, blocks of 150 percent were heard as nothing, where one sample of silence in a held chord was heard.

A block that is silent (peak under 1e-6) after two seconds of silent output (`QUIET`, `IDLE_AFTER_SECONDS`) is counted in the mean load but never as the worst: REAPER lets a silent plugin's threads sleep, and the block that wakes them is slow for the host's reasons; it pays the debt down and adds nothing. The controller says falling behind unasked (docs/controller/tree.md, section 9).

### 10.1. The name the host's track gives

Where the host has CLAP's track info extension, the instance takes the name of its track for its own (Rory, 9 December 2026), so that a host with a track for every instance, such as CalmDAW, does not leave each to be named by hand in the controller. It asks once when first activated, and again whenever the host says its track has changed (`MainThread::hear_track`). A name the player gave with Rename is kept: the track names an instance only while it has no name, or has the name the track last gave it (`Editing::name_from_track`). Like a renaming by hand it moves the revision without making a saved patch unsaved, and the controller hears it with the patch. Being the host's own doing, it does not make the host's saved state stale (section 11).

## 11. State

The state is saved in NIH-plug's format, so a project saved by the NIH-plug build loads and one saved now loads in that build: eight bytes of length, little-endian, then JSON with the plugin's `version`, `params` holding each macro not at 0 as `{"f32": value}` under "macroN", `fields.patch` holding the patch file's JSON as a string, and `slots` (section 4.7), which the older build ignores. Loading checks the length against what there is, so random bytes are refused rather than read as a length to reserve.

A state loaded while active replaces the patch at once (`Editing::replace_with`) and asks for a restart if the latency changed; one loaded before activation waits for it. The host is told the parameters changed. The patch's name and author are saved with it; the velocity add and table undo are not.

The host is told when the state it holds is stale (Rory, 9 December 2026): every 100 ms the link compares the patch's revision with the one the host was last told of (`link::Shared::tell_host_of_patch`), and where it has moved, the main thread calls the host's `state.mark_dirty`. So a host that keeps the patch with a song, as REAPER and CalmDAW do, knows after an edit in the controller that there is something to save. The first sight of the patch, a state the host has just loaded, and one it has just saved are not changes; activating again, which counts the revision on, is none either.

A patch loaded in place of another carries none of the old patch's module state: a document has a lineage, kept by every copy and edit, and the planner carries state only within one lineage (docs/engine/state.md).

## 12. Logging

`log` appends lines, each with a Unix time in seconds, to `%LOCALAPPDATA%\CalmSynth\log.txt` (on the Mac, ~/Library/Application Support/CalmSynth/log.txt: `protocol::data_folder`). Never called on the audio thread. It records activation (rate, largest block, whether there is a thread pool and how many tasks), latency changes and the restarts they ask for, parameter rescans, connections to the controller, and states that could not be read.

## 13. Building and validation

`.\build-clap.ps1` runs `cargo build --release -p calmsynth-plugin` and copies target\release\calmsynth_plugin.dll to build\CalmSynth.clap, for REAPER to find there. REAPER holds the file open while the plugin is loaded, and often after the last instance is gone, until REAPER closes; the script says so when it cannot replace the file. Close REAPER before building.

A CalmSynth package carries the plugin, as clap\CalmSynth.clap, and the command line, calmsynth.exe, beside the controller (controller\CalmSynth\Lightspeed.CalmSynth.csproj), so an install is always a plugin and a controller that speak the same protocol. A publish runs cargo for both first; a Debug build carries what target\release has. The controller's first tick in a shell puts the plugin where hosts look (`PluginLink`, 10 November 2026): a junction named CalmSynth in the per-user folder the CLAP standard names, %LOCALAPPDATA%\Programs\Common\CLAP, pointing at the running install's clap folder, so a player sets no scan path. A junction because any user may make one, where a symbolic link needs Developer Mode. It follows an update or a rollback, and moves while a host holds the plugin, since the host holds the file and not the junction; the old install it holds is kept out of every scan by Lightspeed's sweep until the host lets go. A host already running keeps what it loaded until it loads the plugin again: for REAPER, a restart. A folder of the player's own named CalmSynth there is left alone, and why is said. So the dev loop for the plugin is build-clap.ps1, then `dotnet build` in controller\, which packs it into the package a Debug shell installs; a host that also scans build\ finds two CalmSynths. The command line is looked for in the controller's setting, then beside the controller, then on the path; a setting made before the package carried it is forgotten once, unless it points into a cargo target\release or target\debug folder (`CalmSynthSettings.MigrateCommandLine`).

On the Mac (8 December 2026), `./build-mac.sh` builds the plugin crate as a static library with its `wrapped` feature, which exports the entry as `calmsynth_clap_entry` rather than `clap_entry`, and mac/CMakeLists.txt makes it a CLAP, a VST3 and an Audio Unit (v2) with clap-wrapper's `make_clapfirst_plugins`. mac/entry.cpp is the bundles' `clap_entry`: it hands every call on to the Rust entry and answers clap-wrapper's Audio Unit factory, which names the instrument aumu CmSy and the effect aufx CmFx, both of manufacturer Calm (CalmComputers). auval passes both; Steinberg's validator passes the VST3, 94 tests of 94. build-mac.sh signs each bundle ad hoc as a whole (`codesign --deep -s -`): the linker signs only the binary, and Live's scanner refuses such a bundle ("code has no resources but signature indicates they must be present"). Tried live on 8 December 2026: Live 12.4 found both VST3s and loaded the Audio Unit, which connected to the controller under Lightspeed, and `calmsynth instances` listed it. Both log a few thousand "an error occurred when formatting an argument" lines from the host's log: the text of a free slot, which has none (`value_to_text` answers it with an error, as on Windows). The sockets on the Mac are the standard library's (`protocol::socket`), where Windows' are uds_windows'. A Mac package carries the three bundles in clap/, vst3/ and components/ beside the controller, and the command line as calmsynth; the controller's first tick copies the bundles into ~/Library/Audio/Plug-Ins, in CLAP, VST3 and Components (`MacPlugins`). Copies, where Windows has a junction, because the Audio Unit registrar does not register a component reached through a symbolic link. A copy is replaced when it differs from the running install's, and a bundle of the same name that is not CalmSynth's (by its Info.plist) is left alone, and why is said.

The plugin crate depends on calmsynth-render, for rendering a patch to a file.

clap-validator (github.com/free-audio/clap-validator) under clack: when first run, 44 checks, 34 passed, none failed, 10 skipped. On 6 November 2026, each of the two plugins: 44 checks, 29 passed, 10 skipped, and 5 failed alike for both, all of the parameters and state (docs/bugs/clap-validator-parameters-and-state.md); the instrument alone failed the same 5 on the commit before the effect and the inputs were added. Under NIH-plug four had failed, all NIH-plug's own: three of state saved and reloaded with parameters set while processing coming back at their defaults, and a crash on random bytes as state.

## 14. Tests

* patch.rs: the default patch sounds at a quarter while its key is held and plays a chord below full scale; the effect's starting patch passes its input straight through, keys or none.
* lib.rs: the default patch saved and loaded to the bit; the velocity add at its ends; the macros' IDs; the state saved and loaded with slots; a state NIH-plug saved loads, and nonsense is refused.
* params.rs: no macro ID is a slot ID; every rest and setting takes a slot named after its module with its range and text; a gone module frees its slots and they are not reused until the pool goes round; a renamed module renames its slots; a macro is named after its reader; a macro whose range changes goes to its middle or 0 and the host is told, once, and one restored with a state keeps its value; slots saved by name are found again; a setting slot makes the change the host asks; a wavetable folder gives each table a slot over its files; a modulation takes the range of what it moves; named macros, then slots, then the rest; number text.
* editing.rs: initializing with no init patch gives the wavetable sine and keeps the instance's name and velocity add; the patch set as init is what initializing loads, credited, until it is reset, and resetting twice is no fault; an init patch that cannot be read gives the sine and says so; what makes a patch unsaved and saved again; a value from the host moves a rest or changes a setting, and a load keeps the slots; an edit that changes the latency is kept for the host; a rest builds no plan; a velocity add reaches the audio thread and builds no plan; the host's track names an instance the player has not, and not one the player has; the author is saved and comes from a patch loaded; table edits and undo; a table renamed and undone; the patch rendered to a file and left as it was; inserts, replace, and refusals.
* link.rs: a controller over a real socket hears the patch and changes it, and the host's state is stale only once it has; an idle block is in the mean and never the worst.
* playing.rs: keys played at their samples; stopping.
* patch.rs: a note at a quarter of full scale that stops with its key; a chord below full scale.
* testing/tests/kinds.rs holds every input's automation range to contain its rest.

## 15. Open

* Opening the plugin's window in the host could focus its tree in the controller, starting the controller if it is not running. Not built.
* REAPER still lists the hidden free slots and unread macros at the end of its parameter list. A smaller pool would shorten the list at the price of a restart when it fills; not done.
* A macro module added or removed restarts the plugin to reorder the list. Leaving the macro where its slot falls until the next activation would avoid cutting notes.
* A host's lane on a renamed input of the instrument kit is not carried over (docs/files/patchfile.md, section 4).
* The velocity add could take a slot if wanted.
* Half-pedalling: the pedal is a switch through the plugin, protocol, and engine (MIDI controller 64 at 64 or more is down); a half pedal would need a number.
