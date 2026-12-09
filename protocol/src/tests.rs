//! One sample of every message, kept as JSON in the fixtures directory. Each test checks that the
//! message serialises to its fixture and the fixture reads back as the message; with
//! CALMSYNTH_RECORD=1 set, it writes the fixture instead. The controller's tests read the same
//! files.

use std::path::PathBuf;

use super::*;

fn fixture(name: &str) -> PathBuf {
    PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("fixtures").join(format!("{name}.json"))
}

fn check<T>(name: &str, message: T)
where
    T: Serialize + for<'a> Deserialize<'a> + PartialEq + std::fmt::Debug,
{
    let json = serde_json::to_string_pretty(&message).unwrap() + "\n";
    let path = fixture(name);
    if std::env::var_os("CALMSYNTH_RECORD").is_some() {
        std::fs::write(&path, &json).unwrap();
    }
    let kept =
        std::fs::read_to_string(&path).unwrap_or_else(|_| panic!("no fixture {name}; run with CALMSYNTH_RECORD=1"));
    assert_eq!(json.replace("\r\n", "\n"), kept.replace("\r\n", "\n"), "{name} has drifted");
    let read: T = serde_json::from_str(&kept).unwrap();
    assert_eq!(read, message);
}

fn sample_patch() -> Patch {
    let input = |name: &str, audio: bool, usually| Input {
        name: name.into(),
        stereo: true,
        audio,
        rest: 0.0,
        unit: if audio { "" } else { "semitones" }.into(),
        nudge: if audio { 0.0 } else { 1.0 },
        used: true,
        usually,
        description: format!("What the {name} is."),
        category: String::new(),
        across: String::new(),
        randomized: !audio,
        pinned: name == "pitch",
        options: Vec::new(),
        label: String::new(),
        partials: false,
        takes: String::new(),
    };
    Patch {
        name: Some("Bass".into()),
        author: Some("Rory A. Michie (CalmComputers)".into()),
        author_tag: Some("CC".into()),
        description: Some("A bass for drops.\nIts wobble is macro 1.".into()),
        velocity_add: 20,
        modules: vec![
            Module {
                id: 0,
                name: "output".into(),
                kind: "output".into(),
                description: "What the host hears.".into(),
                core: true,
                modulation: false,
                voicing: Voicing::Global,
                voicing_fixed: true,
                muted: false,
                soloed: false,
                silenced: false,
                bypassed: false,
                pinned: false,
                governs: None,
                chain: None,
                makes_sound: false,
                flow: None,
                face: None,
                inputs: vec![input("audio", true, Combines::Adds)],
                outputs: vec![],
                settings: vec![],
            },
            Module {
                id: 1,
                name: "waves1".into(),
                kind: "basic waves".into(),
                description: "Clean sine, triangle, saw, and square waves.".into(),
                core: false,
                modulation: false,
                voicing: Voicing::PerVoice,
                voicing_fixed: false,
                muted: true,
                soloed: false,
                silenced: false,
                bypassed: false,
                pinned: false,
                governs: None,
                chain: None,
                makes_sound: false,
                flow: None,
                face: None,
                inputs: vec![
                    input("pitch", false, Combines::Adds),
                    Input { label: "detune".into(), ..input("phase", false, Combines::Adds) },
                    Input { category: "unison".into(), ..input("unison detune", false, Combines::Adds) },
                    Input {
                        category: "minimixer".into(),
                        unit: String::new(),
                        randomized: false,
                        options: ["off", "measured", "static"].map(String::from).to_vec(),
                        ..input("minimixer auto gain", false, Combines::Adds)
                    },
                ],
                outputs: vec![Output {
                    name: "audio".into(),
                    stereo: true,
                    audio: true,
                    lowest: -1.0,
                    highest: 1.0,
                    description: "The oscillator's sound.".into(),
                    category: String::new(),
                    partials: false,
                }],
                settings: vec![
                    Setting {
                        name: "shape".into(),
                        value: SettingValue::Choice {
                            chosen: 2,
                            options: ["sine", "triangle", "saw", "square"].map(String::from).to_vec(),
                        },
                        description: "Which wave it plays.".into(),
                        category: String::new(),
                        randomized: true,
                        pinned: false,
                        unused: false,
                        nudge: 0.0,
                    },
                    Setting {
                        name: "key tracking".into(),
                        value: SettingValue::Number { value: 1.0, unit: String::new() },
                        description: "How far the pitch follows the keyboard.".into(),
                        category: String::new(),
                        randomized: true,
                        pinned: true,
                        unused: false,
                        nudge: 0.1,
                    },
                    Setting {
                        name: "runs free".into(),
                        value: SettingValue::Switch { on: false },
                        description: String::new(),
                        category: String::new(),
                        randomized: false,
                        pinned: false,
                        unused: true,
                        nudge: 0.0,
                    },
                    Setting {
                        name: "unison copies".into(),
                        value: SettingValue::Whole { value: 1, least: 1, most: 16 },
                        description: String::new(),
                        category: "unison".into(),
                        randomized: false,
                        pinned: false,
                        unused: false,
                        nudge: 0.0,
                    },
                ],
            },
            Module {
                id: 2,
                name: "sampler1".into(),
                kind: "sampler".into(),
                description: "A sampler.".into(),
                core: false,
                modulation: false,
                voicing: Voicing::PerVoice,
                voicing_fixed: false,
                muted: false,
                soloed: true,
                silenced: false,
                bypassed: false,
                pinned: false,
                governs: None,
                chain: None,
                makes_sound: false,
                flow: None,
                face: None,
                inputs: vec![input("pitch", false, Combines::Adds)],
                outputs: vec![],
                settings: vec![
                    Setting {
                        category: String::new(),
                        name: "sample".into(),
                        value: SettingValue::Sample {
                            name: "kick.wav".into(),
                            missing: true,
                            changed: false,
                            absolute: Some(r"C:\Samples\Drums\kick.wav".into()),
                            relative: Some(r"Drums\kick.wav".into()),
                        },
                        description: "The recording.".into(),
                        randomized: false,
                        pinned: false,
                        unused: false,
                        nudge: 0.0,
                    },
                    Setting {
                        category: String::new(),
                        name: "root key".into(),
                        value: SettingValue::Key { value: 36 },
                        description: "The key it plays as recorded.".into(),
                        randomized: false,
                        pinned: false,
                        unused: false,
                        nudge: 0.0,
                    },
                    Setting {
                        category: "point 1".into(),
                        name: "point 1 formula".into(),
                        value: SettingValue::Formula { text: "t^2".into(), about: FormulaAbout::Curve },
                        description: "The curve, as a formula of t.".into(),
                        randomized: false,
                        pinned: false,
                        unused: false,
                        nudge: 0.0,
                    },
                    Setting {
                        category: String::new(),
                        name: "code".into(),
                        value: SettingValue::Code {
                            text: "y = x\nz = q".into(),
                            problem: Some("line 2: there is no q: nothing is declared or assigned by that name".into()),
                            conversions: vec!["line 1: level, in db, taken as its gain".into()],
                        },
                        description: "The program.".into(),
                        randomized: false,
                        pinned: false,
                        unused: false,
                        nudge: 0.0,
                    },
                ],
            },
            Module {
                id: 3,
                name: "Mini".into(),
                kind: "flow".into(),
                description: "A flow.".into(),
                core: false,
                modulation: false,
                voicing: Voicing::Global,
                voicing_fixed: true,
                muted: false,
                soloed: false,
                silenced: false,
                bypassed: false,
                pinned: false,
                governs: None,
                chain: None,
                makes_sound: false,
                flow: None,
                face: None,
                inputs: vec![],
                outputs: vec![],
                settings: vec![Setting {
                    category: String::new(),
                    name: "description".into(),
                    value: SettingValue::Text { text: "A small synthesizer.".into() },
                    description: "What the flow is.".into(),
                    randomized: false,
                    pinned: false,
                    unused: false,
                    nudge: 0.0,
                }],
            },
            Module {
                id: 4,
                name: "control1".into(),
                kind: "control".into(),
                description: "A control of a flow.".into(),
                core: false,
                modulation: false,
                voicing: Voicing::Follow,
                voicing_fixed: false,
                muted: false,
                soloed: false,
                silenced: false,
                bypassed: false,
                pinned: false,
                governs: None,
                chain: None,
                makes_sound: false,
                flow: Some(3),
                face: Some(Face {
                    label: "shape".into(),
                    category: vec!["Oscillators".into(), "Oscillator 2".into()],
                    kind: FaceKind::Choice,
                    description: "The wave. At 2, a saw.".into(),
                    options: vec!["triangle".into(), "saw".into(), "square".into()],
                    exposes: None,
                    part: String::new(),
                    shown_by: "oscillator 2 on".into(),
                    shown_on: vec!["on".into()],
                    fit: None,
                }),
                inputs: vec![input("choice", false, Combines::Adds)],
                outputs: vec![],
                settings: vec![],
            },
            // A knob outside every category, chosen for the fitter: its face has neither
            // categories nor options, which a controller relaying the patch to a client must leave
            // out, not null.
            Module {
                id: 5,
                name: "control2".into(),
                kind: "control".into(),
                description: "A control of a flow.".into(),
                core: false,
                modulation: false,
                voicing: Voicing::Follow,
                voicing_fixed: false,
                muted: false,
                soloed: false,
                silenced: false,
                bypassed: false,
                pinned: false,
                governs: None,
                chain: None,
                makes_sound: false,
                flow: Some(3),
                face: Some(Face {
                    label: "drive".into(),
                    category: vec![],
                    kind: FaceKind::Number,
                    description: "How hard it is driven.".into(),
                    options: vec![],
                    exposes: None,
                    part: String::new(),
                    shown_by: String::new(),
                    shown_on: vec![],
                    fit: Some(FaceFit { confidence: Confidence::Middle, lowest: 0.0, highest: 10.0 }),
                }),
                inputs: vec![input("drive", false, Combines::Adds)],
                outputs: vec![],
                settings: vec![],
            },
            // A metamodule: a time multiplier, which governs the oscillator.
            Module {
                id: 6,
                name: "time multiplier 1".into(),
                kind: "time multiplier".into(),
                description: "A metamodule that changes how other modules keep time.".into(),
                core: false,
                modulation: false,
                voicing: Voicing::Follow,
                voicing_fixed: false,
                muted: false,
                soloed: false,
                silenced: false,
                bypassed: false,
                pinned: false,
                governs: Some("time".into()),
                flow: None,
                face: None,
                chain: None,
                makes_sound: false,
                inputs: vec![Input {
                    stereo: false,
                    rest: 1.0,
                    unit: String::new(),
                    nudge: 0.05,
                    ..input("multiplier", false, Combines::Multiplies)
                }],
                outputs: vec![],
                settings: vec![],
            },
        ],
        connections: vec![
            Connection {
                id: 0,
                from: End { module: 1, port: 0 },
                to: End { module: 0, port: 0 },
                side: Side::Both,
                delayed: false,
                combines: Combines::Adds,
            },
            // The oscillator into the left of its own phase.
            Connection {
                id: 1,
                from: End { module: 1, port: 0 },
                to: End { module: 1, port: 1 },
                side: Side::Left,
                delayed: true,
                combines: Combines::Adds,
            },
        ],
        governings: vec![Governing { id: 2, from: 6, to: 1, delayed: false }],
    }
}

#[test]
fn hello() {
    check(
        "hello",
        FromPlugin::Hello(Hello {
            protocol: PROTOCOL,
            synth: "CalmSynth".into(),
            version: "0.1.0".into(),
            instance: "5f3a9c1e".into(),
            name: Some("Bass".into()),
            catalogue: vec![
                Kind {
                    key: "basic waves".into(),
                    title: "basic waves".into(),
                    tags: vec!["oscillators".into(), "CalmSynth".into()],
                    description: "Clean sine, triangle, saw, and square waves.".into(),
                    details: vec!["Origin: CalmSynth".into(), "Inputs: 1 sound, 4 parameters".into()],
                },
                Kind {
                    key: "Korg 35 (Surge XT)".into(),
                    title: "Korg 35".into(),
                    tags: vec!["filters".into(), "Surge XT".into()],
                    description: "Korg's MS-20 filter.".into(),
                    details: vec!["Origin: Surge XT".into()],
                },
            ],
            tags: vec![
                Tag { name: "filters".into(), description: "Filters.".into(), top: true },
                Tag { name: "Surge XT".into(), description: "Ported from Surge XT.".into(), top: false },
            ],
        }),
    );
}

#[test]
fn info() {
    check(
        "info",
        FromPlugin::Info(Info {
            host: "REAPER 7.42".into(),
            sample_rate: 48_000.0,
            largest_block: 512,
            latency: 0,
            thread_pool: true,
            tasks: 8,
            voices: 16,
            sounding: 3,
            memory: 1_234_567,
            blocks: 750,
            load: 0.125,
            worst_load: 0.5,
            macros: vec![MacroValue { number: 3, value: 0.5 }],
            worst_after: Some(0.25),
            worst_sounding: 3,
            worst_debt: 0.004,
            inputs: vec![0.5, 0.0, 0.0, 0.0],
        }),
    );
}

#[test]
fn readings() {
    check(
        "macros",
        FromPlugin::Macros(Macros {
            macros: vec![MacroValue { number: 1, value: 0.5 }, MacroValue { number: 4, value: 0.0 }],
        }),
    );
    check(
        "rests",
        FromPlugin::Rests(Rests {
            rests: vec![RestMoved { module: 1, port: 0, value: 12.0 }, RestMoved { module: 4, port: 1, value: 0.25 }],
        }),
    );
    check(
        "reading",
        FromPlugin::Reading(Reading {
            module: 7,
            voice: Some(2),
            time: 48_000,
            reads: "frequency".into(),
            left: vec![Some(440.0)],
            right: vec![Some(440.0)],
        }),
    );
    check(
        "reading-range",
        FromPlugin::Reading(Reading {
            module: 3,
            voice: None,
            time: 96_000,
            reads: "range".into(),
            left: vec![Some(-0.5), Some(0.25)],
            right: vec![None, None],
        }),
    );
}

#[test]
fn patch() {
    check("patch", FromPlugin::Patch(PatchMessage { revision: 3, patch: sample_patch(), unsaved: true }));
}

#[test]
fn replies() {
    check(
        "reply-done",
        FromPlugin::Reply(Reply {
            id: 7,
            revision: 4,
            error: None,
            made: None,
            table: None,
            said: Vec::new(),
            read: None,
        }),
    );
    check(
        "reply-made",
        FromPlugin::Reply(Reply {
            id: 8,
            revision: 5,
            error: None,
            made: Some(6),
            table: None,
            said: Vec::new(),
            read: None,
        }),
    );
    check(
        "reply-refused",
        FromPlugin::Reply(Reply {
            id: 9,
            revision: 5,
            error: Some("every patch has that module, and only one".into()),
            made: None,
            table: None,
            said: Vec::new(),
            read: None,
        }),
    );
    // A table of two frames, a sine and a silence, read with the first frame's harmonics.
    check(
        "reply-table",
        FromPlugin::Reply(Reply {
            id: 10,
            revision: 5,
            error: None,
            made: None,
            table: Some(TableReading {
                name: "Basic Shapes".into(),
                frames: vec![
                    FrameMeasure { peak: 1.0, rms: 0.75, dc: 0.0, brightness: 1.5, harmonics: 2, highest: 3, odd: 1.0 },
                    FrameMeasure { peak: 0.0, rms: 0.0, dc: 0.0, brightness: 0.0, harmonics: 0, highest: 0, odd: 0.0 },
                ],
                undo: 2,
                frame: Some(FrameReading {
                    frame: 1,
                    amplitudes: vec![1.0, 0.0, 0.25],
                    phases: vec![0.0, 0.0, 0.5],
                    points: Vec::new(),
                }),
                reads_as: TableReads::Wave,
                reference: None,
                said: Vec::new(),
            }),
            said: Vec::new(),
            read: None,
        }),
    );
    // A filter table's, read as responses, and a shaper table's, read as curves.
    let measure = FrameMeasure { peak: 1.0, rms: 0.7, dc: 0.0, brightness: 12.0, harmonics: 40, highest: 40, odd: 0.5 };
    check(
        "reply-table-response",
        FromPlugin::Reply(Reply {
            id: 10,
            revision: 5,
            error: None,
            made: None,
            table: Some(TableReading {
                name: "sweep".into(),
                frames: vec![measure],
                undo: 0,
                frame: Some(FrameReading {
                    frame: 1,
                    amplitudes: vec![1.0, 0.5],
                    phases: vec![0.0, 0.0],
                    points: Vec::new(),
                }),
                reads_as: TableReads::Response,
                reference: Some(24.0),
                said: vec!["low pass, -6.0 dB at the cutoff, falls 24 dB an octave".into()],
            }),
            said: Vec::new(),
            read: None,
        }),
    );
    check(
        "reply-table-curve",
        FromPlugin::Reply(Reply {
            id: 10,
            revision: 5,
            error: None,
            made: None,
            table: Some(TableReading {
                name: "drive".into(),
                frames: vec![measure],
                undo: 0,
                frame: Some(FrameReading {
                    frame: 1,
                    amplitudes: vec![0.6],
                    phases: vec![0.0],
                    points: vec![-1.0, -0.5, 0.0, 0.5, 1.0],
                }),
                reads_as: TableReads::Curve,
                reference: None,
                said: vec!["clean, the sound as it is".into()],
            }),
            said: Vec::new(),
            read: None,
        }),
    );
    // An insert from a patch, with what it says.
    check(
        "reply-made-saying",
        FromPlugin::Reply(Reply {
            id: 11,
            revision: 6,
            error: None,
            made: Some(9),
            table: None,
            said: vec![
                "waves1 is waves2 here.".into(),
                "filter1's cutoff loses its modulation from LFO1, which was not chosen.".into(),
            ],
            read: None,
        }),
    );
    // A patch read from a file, to choose modules of.
    check(
        "reply-read-patch",
        FromPlugin::Reply(Reply {
            id: 12,
            revision: 6,
            error: None,
            made: None,
            table: None,
            said: Vec::new(),
            read: Some(Box::new(sample_patch())),
        }),
    );
}

#[test]
fn tables() {
    let request = |id, edit| FromController::Request(Request { id, command: Command::EditTable { module: 3, edit } });
    check(
        "request-table-formula",
        request(
            30,
            TableEdit::Formula {
                about: TableAbout::Wave,
                first: 1,
                last: 16,
                formula: "sin(tau * x * frame)".into(),
                phase: None,
                with: None,
            },
        ),
    );
    check(
        "request-table-formula-harmonics",
        request(
            31,
            TableEdit::Formula {
                about: TableAbout::Harmonics,
                first: 2,
                last: 2,
                formula: "if(h % 2 == 1, 1 / h, 0)".into(),
                phase: Some("0".into()),
                with: None,
            },
        ),
    );
    check(
        "request-table-formula-with-a-module",
        request(
            40,
            TableEdit::Formula {
                about: TableAbout::Harmonics,
                first: 1,
                last: 64,
                formula: "if(a2 > 0.001, a, 0)".into(),
                phase: None,
                with: Some(SecondTable::Module { module: 4 }),
            },
        ),
    );
    check(
        "request-table-formula-with-a-file",
        request(
            41,
            TableEdit::Formula {
                about: TableAbout::Wave,
                first: 1,
                last: 1,
                formula: "wave2(x + 0.2 * w)".into(),
                phase: None,
                with: Some(SecondTable::File { path: "C:\\Tables\\vowels.wav".into() }),
            },
        ),
    );
    check(
        "request-table-harmonic",
        request(32, TableEdit::Harmonic { frame: 1, harmonic: 3, amplitude: 0.5, phase: 0.25 }),
    );
    check(
        "request-table-sort",
        request(33, TableEdit::Sort { first: 1, last: 256, key: "brightness".into(), descending: true }),
    );
    check("request-table-duplicate", request(34, TableEdit::Duplicate { frame: 4 }));
    check("request-table-remove", request(35, TableEdit::Remove { first: 2, last: 3 }));
    check("request-table-move", request(36, TableEdit::Move { from: 5, to: 1 }));
    check("request-table-resize", request(37, TableEdit::Resize { frames: 256 }));
    check("request-table-normalize", request(38, TableEdit::Normalize { each: false }));
    check(
        "request-table-resample",
        request(
            39,
            TableEdit::Resample {
                length: 2.0,
                tempo_sync: true,
                frames: 256,
                velocity: 0.8,
                pre_roll: None,
                normalize: ResampleNormalize::EachFrame,
                seed: None,
            },
        ),
    );
    check(
        "request-table-slice",
        request(40, TableEdit::Slice { path: r"C:\Samples\growl.wav".into(), hertz: Some(19.4), frames: 256 }),
    );
    check(
        "request-table-import",
        request(
            40,
            TableEdit::Import {
                path: r"C:\Samples\vox.wav".into(),
                slicing: Slicing::Envelope,
                frames: 256,
                hertz: None,
                window: 2048,
            },
        ),
    );
    check(
        "request-table-import-true-envelope",
        request(
            40,
            TableEdit::Import {
                path: r"C:\Samples\vox.wav".into(),
                slicing: Slicing::TrueEnvelope,
                frames: 256,
                hertz: None,
                window: 4096,
            },
        ),
    );
    check("request-table-undo", request(41, TableEdit::Undo));
    check(
        "request-table-flatten",
        request(45, TableEdit::Flatten { first: 1, last: 256, slope: -6.0, amount: 0.75, width: 0.5 }),
    );
    check("request-table-rename", request(44, TableEdit::Rename { name: "vowel a".into() }));
    check(
        "request-read-table",
        FromController::Request(Request { id: 42, command: Command::ReadTable { module: 3, frame: Some(2) } }),
    );
    check(
        "request-save-table",
        FromController::Request(Request {
            id: 43,
            command: Command::SaveTable { module: 3, path: r"C:\Tables\Mine.wav".into() },
        }),
    );
}

#[test]
fn requests() {
    let request = |id, command| FromController::Request(Request { id, command });
    let end = |module, port| End { module, port };
    check("request-connect", request(1, Command::Connect { from: end(1, 0), to: end(0, 0), side: Side::Both }));
    check("request-govern", request(1, Command::Govern { from: 6, to: 1 }));
    check(
        "request-insert-meta",
        request(
            1,
            Command::Insert { place: Place::Meta { module: 1 }, module_kind: "time multiplier".into(), flow: None },
        ),
    );
    check("request-connect-side", request(1, Command::Connect { from: end(2, 0), to: end(1, 0), side: Side::Right }));
    check(
        "request-modulate",
        request(2, Command::Modulate { from: end(2, 0), to: end(1, 0), side: Side::Both, minimum: -0.5, maximum: 0.5 }),
    );
    check("request-remove-connection", request(3, Command::RemoveConnection { connection: 0 }));
    check("request-remove-module", request(4, Command::RemoveModule { module: 2 }));
    check("request-split-point", request(4, Command::SplitPoint { module: 2, point: 3, across: false }));
    check("request-split-point-across", request(4, Command::SplitPoint { module: 2, point: 3, across: true }));
    check("request-import-midi-clip", request(4, Command::ImportMidiClip { module: 2, path: "clip.mid".into() }));
    check(
        "request-after-import",
        request(
            4,
            Command::AfterImport {
                module: 2,
                path: "vox.wav".into(),
                slicing: Slicing::Time,
                hertz: None,
                line_up: true,
                play_through: true,
            },
        ),
    );
    check("request-remove-point", request(4, Command::RemovePoint { module: 2, point: 3, across: false }));
    check("request-remove-point-across", request(4, Command::RemovePoint { module: 2, point: 3, across: true }));
    for (name, place) in [
        ("between", Place::Between { connection: 0 }),
        ("before", Place::Before { module: 0, port: 0 }),
        ("leaving", Place::Leaving { module: 0, port: 1 }),
        ("beside", Place::Beside { module: 1 }),
        ("free", Place::Free),
    ] {
        check(
            &format!("request-insert-{name}"),
            request(5, Command::Insert { flow: None, place, module_kind: "lfo".into() }),
        );
    }
    check("request-rename", request(6, Command::Rename { module: 1, name: "wobble".into() }));
    check("request-replace", request(6, Command::Replace { module: 1, module_kind: "wavetable".into() }));
    check("request-duplicate", request(6, Command::Duplicate { module: 1 }));
    check("request-swap-modules", request(6, Command::SwapModules { a: 1, b: 2 }));
    check(
        "request-move-module",
        request(6, Command::MoveModule { module: 1, place: Place::Between { connection: 3 } }),
    );
    check(
        "request-move-connection",
        request(
            6,
            Command::MoveConnection {
                connection: 3,
                from: None,
                to: Some(End { module: 2, port: 1 }),
                side: Side::Left,
            },
        ),
    );
    check("request-swap-connections", request(6, Command::SwapConnections { a: 3, b: 4 }));
    check("request-rename-instance", request(6, Command::RenameInstance { name: "Bass".into() }));
    check(
        "request-set-author",
        request(
            6,
            Command::SetAuthor { author: Some("Rory A. Michie (CalmComputers)".into()), tag: Some("CC".into()) },
        ),
    );
    check(
        "request-set-description",
        request(6, Command::SetDescription { description: Some("A bass for drops.\nIts wobble is macro 1.".into()) }),
    );
    check("request-set-rest", request(7, Command::SetRest { module: 1, port: 0, value: 12.0 }));
    for (name, value) in [
        ("number", SettingChange::Number { value: 0.25 }),
        ("whole", SettingChange::Whole { value: 7 }),
        ("choice", SettingChange::Choice { chosen: 3 }),
        ("switch", SettingChange::Switch { on: true }),
        ("formula", SettingChange::Formula { text: "t^2".into() }),
        ("text", SettingChange::Text { text: "Cutoff, from 0 to 10.".into() }),
        (
            "code",
            SettingChange::Code {
                text: "phase = frac(phase + 440 / sr)\ny = sin(tau * phase)".into(),
                library: Vec::new(),
            },
        ),
        (
            "code-using",
            SettingChange::Code {
                text: "#! use twice\ny = twice(x)".into(),
                library: vec![CodeFile { name: "twice".into(), text: "fn twice(v)\n  return v + v\nend".into() }],
            },
        ),
    ] {
        check(
            &format!("request-set-setting-{name}"),
            request(8, Command::SetSetting { module: 1, setting: "shape".into(), value }),
        );
    }
    check(
        "request-load-wavetable",
        request(9, Command::LoadWavetable { module: 3, path: r"C:\Tables\Harmonic 11.wav".into() }),
    );
    check(
        "request-load-sample",
        request(9, Command::LoadSample { module: 2, path: r"C:\Samples\Drums\kick.wav".into() }),
    );
    check(
        "request-supply-sample",
        request(
            9,
            Command::SupplySample {
                module: 2,
                name: "kick.wav".into(),
                absolute: Some(r"C:\Samples\Drums\kick.flac".into()),
                relative: Some(r"Drums\kick.flac".into()),
                fresh: true,
                rate: 44_100.0,
                channels: 1,
                // 1.0, -0.5, as 32-bit floats, little-endian.
                data: "AACAPwAAAL8=".into(),
                root: Some(36),
                looped: None,
            },
        ),
    );
    check("request-save-patch", request(10, Command::SavePatch { path: r"C:\Patches\Wobble.calmsynth".into() }));
    check("request-load-patch", request(11, Command::LoadPatch { path: r"C:\Patches\Wobble.calmsynth".into() }));
    check("request-initialize", request(11, Command::Initialize));
    check("request-set-init-patch", request(11, Command::SetInitPatch));
    check("request-reset-init-patch", request(11, Command::ResetInitPatch));
    check("request-read-patch", request(12, Command::ReadPatch { path: r"C:\Patches\Wobble.calmsynth".into() }));
    check("request-import-serum", request(12, Command::ImportSerum { path: r"C:\Presets\Wobble.fxp".into() }));
    check("request-import-dx7", request(12, Command::ImportDx7 { path: r"C:\Sysex\ROM1A.syx".into(), voice: 11 }));
    check(
        "request-insert-from",
        request(
            13,
            Command::InsertFrom {
                path: r"C:\Patches\Wobble.calmsynth".into(),
                modules: vec!["waves1".into(), "filter1".into(), "filter2".into()],
                place: Place::Before { module: 3, port: 0 },
            },
        ),
    );
    check(
        "request-replace-from",
        request(
            14,
            Command::ReplaceFrom {
                path: r"C:\Patches\Wobble.calmsynth".into(),
                modules: vec!["filter1".into()],
                module: 4,
            },
        ),
    );
    check(
        "request-render",
        request(
            11,
            Command::Render { key: 45, seconds: 1.5, velocity: 0.8, path: r"C:\Renders\Wobble A 2.wav".into() },
        ),
    );
    check(
        "request-preview",
        request(12, Command::Preview { path: r"C:\Presets\Wobble.fxp".into(), voice: 1, key: 48, gain: 0.5 }),
    );
    check("request-set-preview-gain", request(13, Command::SetPreviewGain { gain: 0.25 }));
    check("request-stop-preview", request(14, Command::StopPreview));
    check("request-set-combines", request(10, Command::SetCombines { connection: 0, combines: Combines::Multiplies }));
    check("request-set-delayed", request(11, Command::SetDelayed { connection: 0, delayed: true }));
    check("request-set-voicing", request(12, Command::SetVoicing { module: 1, voicing: Voicing::Global }));
    check(
        "request-play",
        request(
            19,
            Command::Play {
                notes: vec![
                    PlayedNote { seconds: 0.0, key: 57, velocity: Some(0.8), pedal: None },
                    PlayedNote { seconds: 1.5, key: 57, velocity: None, pedal: None },
                    PlayedNote { seconds: 1.5, key: 0, velocity: None, pedal: Some(false) },
                ],
            },
        ),
    );
    check("request-stop-notes", request(20, Command::StopNotes));
    check("request-set-muted", request(22, Command::SetMuted { module: 1, muted: true }));
    check("request-set-soloed", request(23, Command::SetSoloed { module: 2, soloed: true }));
    check("request-clear-mutes", request(24, Command::ClearMutes));
    check("request-clear-solos", request(25, Command::ClearSolos));
    check("request-set-bypassed", request(26, Command::SetBypassed { module: 3, bypassed: true }));
    check("request-clear-bypasses", request(27, Command::ClearBypasses));
    check(
        "request-insert-into-flow",
        request(28, Command::Insert { place: Place::Free, module_kind: "control".into(), flow: Some(3) }),
    );
    check("request-save-flow", request(29, Command::SaveFlow { module: 3, path: r"C:\Flows\mini.calmflow".into() }));
    check(
        "request-insert-flow",
        request(
            30,
            Command::InsertFlow {
                path: r"C:\Flows\mini.calmflow".into(),
                flow: None,
                place: Some(Place::Before { module: 0, port: 0 }),
                replace: None,
            },
        ),
    );
    check("request-update-flow", request(31, Command::UpdateFlow { module: 3 }));
    check(
        "request-randomize",
        request(
            35,
            Command::Randomize {
                module: 3,
                category: vec!["Filter".into()],
                amount: 0.25,
                seed: 7,
                may_be_silent: false,
            },
        ),
    );
    check(
        "request-randomize-module",
        request(37, Command::Randomize { module: 1, category: Vec::new(), amount: 0.3, seed: 9, may_be_silent: true }),
    );
    check(
        "request-randomize-patch",
        request(38, Command::RandomizePatch { amount: 1.0, seed: 11, may_be_silent: false }),
    );
    check("request-undo-randomize", request(39, Command::UndoRandomize));
    check(
        "request-set-pinned",
        request(40, Command::SetPinned { module: 1, part: Some("cutoff".into()), pinned: true }),
    );
    check("request-set-pinned-module", request(41, Command::SetPinned { module: 1, part: None, pinned: false }));
    check(
        "request-set-controls",
        request(36, Command::SetControls { values: vec![ControlValue { module: 4, value: 2.0 }] }),
    );
    check(
        "request-load-table-into",
        request(
            34,
            Command::LoadTableInto { module: 4, setting: "table 2".into(), path: r"C:\Tables\square.wav".into() },
        ),
    );
    check("request-make-flow", request(32, Command::MakeFlow { modules: vec![1, 2] }));
    check("request-dissolve-flow", request(33, Command::DissolveFlow { module: 3 }));
    check("request-set-velocity-add", request(21, Command::SetVelocityAdd { add: -20 }));
    check("request-set-safety", request(21, Command::SetSafety { limiter: false, tone: Tone::Own }));
    check("request-set-macro", request(21, Command::SetMacro { number: 2, value: 0.75 }));
    check(
        "request-set-folders",
        request(
            21,
            Command::SetFolders { wavetables: Some("C:\\Users\\Rory\\Wavetables".into()), samples: None, code: None },
        ),
    );
    check(
        "request-set-folders-code",
        request(
            21,
            Command::SetFolders { wavetables: None, samples: None, code: Some("C:\\Users\\Rory\\Code".into()) },
        ),
    );
    check(
        "request-load-code",
        request(
            22,
            Command::LoadCode { module: 4, path: "C:\\Users\\Rory\\Code\\saw.ccm".into(), library: Vec::new() },
        ),
    );
    check(
        "request-copy-module",
        request(35, Command::CopyModule { module: 4, path: r"C:\Clips\filter1.calmsynth".into() }),
    );
    check(
        "request-paste",
        request(
            36,
            Command::Paste {
                path: r"C:\Clips\filter1.calmsynth".into(),
                place: Place::Between { connection: 2 },
                remove: Some(4),
            },
        ),
    );
    check(
        "request-save-code",
        request(23, Command::SaveCode { module: 4, path: "C:\\Users\\Rory\\Code\\saw.ccm".into() }),
    );
}

/// What passes between the controller and a client, which the controller's tests read too.
#[test]
fn clients() {
    check("client-hello", FromClient::ClientHello { protocol: PROTOCOL });
    check(
        "client-request",
        FromClient::Request {
            instance: "4f3a9c2e1b7d6a58".into(),
            id: 7,
            command: Command::SetRest { module: 1, port: 0, value: 12.0 },
        },
    );
    let patch = PatchMessage { revision: 4, patch: sample_patch(), unsaved: false };
    check(
        "client-instances",
        ToClient::Instances {
            instances: vec![Connected {
                instance: "4f3a9c2e1b7d6a58".into(),
                name: "Bass".into(),
                patch: patch.clone(),
                info: None,
            }],
        },
    );
    check(
        "client-reply",
        ToClient::Reply {
            instance: "4f3a9c2e1b7d6a58".into(),
            reply: Reply { id: 7, revision: 4, error: None, made: None, table: None, said: Vec::new(), read: None },
            patch,
        },
    );
    check("client-refused", ToClient::Refused { error: "no instance is called Lead".into() });
}

#[test]
fn frames_arrive_in_pieces_of_any_size() {
    let messages = [
        FromPlugin::Reply(Reply {
            id: 1,
            revision: 1,
            error: None,
            made: None,
            table: None,
            said: Vec::new(),
            read: None,
        }),
        FromPlugin::Patch(PatchMessage { revision: 2, patch: sample_patch(), unsaved: false }),
    ];
    let bytes: Vec<u8> = messages.iter().flat_map(frame).collect();
    for piece in [1, 3, 7, 1000] {
        let mut frames = Frames::new();
        let mut read = Vec::new();
        for chunk in bytes.chunks(piece) {
            frames.push(chunk);
            while let Some(message) = frames.next::<FromPlugin>() {
                read.push(message.unwrap());
            }
        }
        assert_eq!(read, messages, "in pieces of {piece}");
    }
}

#[test]
fn a_frame_too_long_is_refused() {
    let mut frames = Frames::new();
    frames.push(&((MOST_FRAME as u32) + 1).to_le_bytes());
    assert!(matches!(frames.next::<FromPlugin>(), Some(Err(FrameError::TooLong(_)))));
}

#[test]
#[cfg(target_os = "macos")]
fn on_the_mac_the_data_folder_is_where_dotnet_puts_local_application_data() {
    // The controller's sockets are in .NET's LocalApplicationData, which on the Mac is
    // ~/Library/Application Support; the plugin and the command line must find them there.
    let home = std::env::var_os("HOME").unwrap();
    let expected = std::path::Path::new(&home).join("Library").join("Application Support").join("CalmSynth");
    assert_eq!(crate::data_folder(), Some(expected.clone()));
    assert_eq!(crate::socket_path(), Some(expected.join("controller.sock")));
}
