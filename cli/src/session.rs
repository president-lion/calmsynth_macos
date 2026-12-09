//! Where the edits go: a patch file, and later a live instance through the controller. Either
//! carries out the protocol's commands, so the command line says what to do the same way to
//! both.

use std::path::{Path, PathBuf};

use calmsynth_engine::Document;
use calmsynth_protocol::{Command, Patch};

/// A command made against a copy of the patch, turned to the module numbers of `instance`, by
/// the module's name, which a patch has once.
pub fn to_instance(copy: &Patch, instance: &Patch, mut command: Command) -> Result<Command, String> {
    let module = match &mut command {
        Command::SetRest { module, .. }
        | Command::SetSetting { module, .. }
        | Command::LoadWavetable { module, .. } => module,
        _ => return Ok(command),
    };
    let name = &copy
        .modules
        .iter()
        .find(|m| m.id == *module)
        .ok_or_else(|| format!("module {module} is not in the copy of the patch"))?
        .name;
    *module = instance
        .modules
        .iter()
        .find(|m| m.name == *name)
        .ok_or_else(|| format!("\"{name}\" is no longer in the patch"))?
        .id;
    Ok(command)
}

pub trait Session {
    /// The patch as it stands.
    fn patch(&self) -> Patch;
    /// The patch for finding its modules and ports by name: as [`Session::patch`], or, where
    /// that is worked out afresh, without what each part is (`patch_for_lookup`).
    fn lookup(&self) -> Patch {
        self.patch()
    }
    /// Carries out a command, saying which module it made, or in words why not.
    fn apply(&mut self, command: Command) -> Result<Option<u32>, String>;
    /// As [`Session::apply`], with what is to be said of it: of an insert from a patch, what
    /// was renamed and what was lost.
    fn apply_saying(&mut self, command: Command) -> Result<(Option<u32>, Vec<String>), String> {
        self.apply(command).map(|made| (made, Vec::new()))
    }
    /// Reads a module's wavetable: what every frame measures, and the harmonics of `frame`,
    /// from 1, where one is named.
    fn read_table(&mut self, module: u32, frame: Option<u32>) -> Result<calmsynth_protocol::TableReading, String>;
    /// The patch as the engine plays it, wavetables and all. A live instance's is saved and
    /// read back, which numbers its modules afresh: find what is in it by [`Session::copy`].
    fn document(&mut self) -> Result<Document, String>;
    /// The patch as the engine plays it, and what is said of that copy, numbered as it is; a
    /// live instance's numbers may differ, and [`to_instance`] turns a command back to them.
    fn copy(&mut self) -> Result<(Document, Patch), String> {
        let document = self.document()?;
        let patch = calmsynth_editing::patch_message(&document, None, 0, 0).patch;
        Ok((document, patch))
    }
    /// The rate the patch is played at, where it is played somewhere.
    fn rate(&self) -> Option<u32> {
        None
    }
    /// The macros not at 0, numbered from 1, where the patch is played somewhere.
    fn macros(&self) -> Vec<(usize, f32)> {
        Vec::new()
    }
    /// Tidies the patch (calmsynth_editing::tidy; docs/engine/tidy.md), saying what was done. A
    /// patch file's; an instance's is saved, tidied as a file, and loaded.
    fn tidy(&mut self) -> Result<Vec<String>, String> {
        Err("tidy works on a patch file: save the instance's patch, tidy the file, and load it".into())
    }
    /// Keeps what was done.
    fn finish(&mut self) -> Result<(), String>;
    /// Marks the patch as it is, so that [`Session::abandon`] can put it back: a batch begins
    /// here, so that one refused partway leaves the patch as it was.
    fn begin(&mut self) -> Result<(), String>;
    /// Puts the patch back as it was at [`Session::begin`].
    fn abandon(&mut self) -> Result<(), String>;
}

/// A patch file, read whole, edited in memory, and written back once everything asked has been
/// done, so that a batch refused partway leaves the file as it was.
pub struct FileSession {
    path: PathBuf,
    document: Document,
    name: Option<String>,
    about: calmsynth_patchfile::About,
    /// Where the file has each macro, numbered from 1, from 0 to 1 as a host would have it.
    macros: Vec<(usize, f32)>,
    changed: bool,
    /// The patch as it was when a batch began.
    kept: Option<(Document, Option<String>, calmsynth_patchfile::About, Vec<(usize, f32)>, bool)>,
}

impl FileSession {
    pub fn open(path: &Path) -> Result<Self, String> {
        let text =
            std::fs::read_to_string(path).map_err(|error| format!("could not read {}: {error}", path.display()))?;
        let saved = calmsynth_patchfile::from_text(&text)?;
        Ok(Self {
            path: path.to_path_buf(),
            document: calmsynth_patchfile::load(&saved)?,
            about: saved.about(),
            macros: saved.macros(),
            name: saved.name,
            changed: false,
            kept: None,
        })
    }

    /// The patch as it stands.
    pub(crate) fn current(&self) -> &calmsynth_engine::Document {
        &self.document
    }

    /// A new patch, not yet written.
    pub fn new(path: &Path, document: calmsynth_engine::Document) -> Self {
        Self {
            path: path.to_path_buf(),
            document,
            name: None,
            about: Default::default(),
            macros: Vec::new(),
            changed: true,
            kept: None,
        }
    }

    pub(crate) fn text(&self) -> String {
        calmsynth_patchfile::to_text(
            &calmsynth_patchfile::save(&self.document, self.name.as_deref())
                .with_about(&self.about)
                .with_macros(&self.document, |number| self.macro_value(number)),
        )
    }

    /// Where the file has macro `number`, from 1: as it says, or where a host starts it, at 0,
    /// or at the middle for one from -1 to 1.
    fn macro_value(&self, number: usize) -> f32 {
        self.macros.iter().find(|m| m.0 == number).map(|m| m.1).unwrap_or_else(|| {
            let bipolar = self.document.macros_read().iter().any(|&(index, bipolar)| index + 1 == number && bipolar);
            if bipolar { 0.5 } else { 0.0 }
        })
    }

    /// Sets where the file has each macro given, numbered from 1, from 0 to 1.
    pub fn set_macros(&mut self, macros: &[(usize, f32)]) {
        for &(number, value) in macros {
            self.macros.retain(|m| m.0 != number);
            self.macros.push((number, value.clamp(0.0, 1.0)));
        }
        self.macros.sort_by_key(|m| m.0);
        self.changed = true;
    }
}

impl Session for FileSession {
    fn patch(&self) -> Patch {
        let mut patch = calmsynth_editing::patch_message(&self.document, self.name.as_deref(), 0, 0).patch;
        patch.author = self.about.author.clone();
        patch.author_tag = self.about.tag.clone();
        patch.description = self.about.description.clone();
        patch
    }

    fn lookup(&self) -> Patch {
        let mut patch = calmsynth_editing::patch_for_lookup(&self.document, self.name.as_deref());
        patch.author = self.about.author.clone();
        patch.author_tag = self.about.tag.clone();
        patch.description = self.about.description.clone();
        patch
    }

    fn apply_saying(&mut self, command: Command) -> Result<(Option<u32>, Vec<String>), String> {
        if !matches!(
            command,
            Command::InsertFrom { .. }
                | Command::ReplaceFrom { .. }
                | Command::ImportMidiClip { .. }
                | Command::LoadCode { .. }
        ) {
            return self.apply(command).map(|made| (made, Vec::new()));
        }
        let mut edited = self.document.clone();
        let done = calmsynth_editing::edit_saying(&mut edited, command, &Default::default())?;
        self.document = edited;
        self.changed = true;
        Ok((done.made.map(calmsynth_engine::ModuleId::number), done.said))
    }

    fn apply(&mut self, command: Command) -> Result<Option<u32>, String> {
        match command {
            Command::RenameInstance { name } => {
                let name = name.trim();
                if name.is_empty() {
                    return Err("a name has something in it".into());
                }
                self.name = Some(name.to_string());
            }
            Command::SetAuthor { author, tag } => {
                let kept =
                    |text: Option<String>| text.map(|text| text.trim().to_string()).filter(|text| !text.is_empty());
                self.about.author = kept(author);
                self.about.tag = kept(tag);
            }
            Command::SetDescription { description } => {
                self.about.description = calmsynth_patchfile::About::kept_description(description.as_deref());
            }
            Command::SavePatch { path } => {
                std::fs::write(&path, self.text()).map_err(|error| format!("could not write {path}: {error}"))?;
                return Ok(None);
            }
            Command::SaveTable { module, path } => {
                calmsynth_editing::save_table(&self.document, calmsynth_engine::ModuleId::from_number(module), &path)?;
                return Ok(None);
            }
            Command::SaveCode { module, path } => {
                calmsynth_editing::save_code(&self.document, calmsynth_engine::ModuleId::from_number(module), &path)?;
                return Ok(None);
            }
            Command::CopyModule { module, path } => {
                calmsynth_editing::copy_module(&self.document, calmsynth_engine::ModuleId::from_number(module), &path)?;
                return Ok(None);
            }
            command @ Command::LoadPatch { .. } => {
                // The file's author and description come with its patch; the name stays, as an instance's does.
                let mut edited = self.document.clone();
                let done = calmsynth_editing::edit_saying(&mut edited, command, &Default::default())?;
                self.document = edited;
                self.about = done.about.unwrap_or_default();
                self.set_macros(&done.macros);
            }
            command => {
                let mut edited = self.document.clone();
                let made = calmsynth_editing::edit(&mut edited, command)?;
                self.document = edited;
                self.changed = true;
                return Ok(made.map(calmsynth_engine::ModuleId::number));
            }
        }
        self.changed = true;
        Ok(None)
    }

    fn read_table(&mut self, module: u32, frame: Option<u32>) -> Result<calmsynth_protocol::TableReading, String> {
        calmsynth_editing::read_table(&self.document, calmsynth_engine::ModuleId::from_number(module), frame, 0)
    }

    fn document(&mut self) -> Result<Document, String> {
        Ok(self.document.clone())
    }

    fn tidy(&mut self) -> Result<Vec<String>, String> {
        let said = calmsynth_editing::tidy(&mut self.document);
        self.changed |= !said.is_empty();
        Ok(said)
    }

    /// Every macro the patch reads, as its module gives it out where the file has it.
    fn macros(&self) -> Vec<(usize, f32)> {
        self.document
            .macros_read()
            .into_iter()
            .map(|(index, bipolar)| {
                let value = self.macro_value(index + 1);
                (index + 1, if bipolar { 2.0 * value - 1.0 } else { value })
            })
            .collect()
    }

    fn finish(&mut self) -> Result<(), String> {
        if self.changed {
            let text = self.text();
            std::fs::write(&self.path, &text)
                .map_err(|error| format!("could not write {}: {error}", self.path.display()))?;
            // Read back as the next run will, with its modules and connections numbered afresh.
            self.document = calmsynth_patchfile::load(&calmsynth_patchfile::from_text(&text)?)?;
            self.changed = false;
        }
        self.kept = None;
        Ok(())
    }

    fn begin(&mut self) -> Result<(), String> {
        self.kept =
            Some((self.document.clone(), self.name.clone(), self.about.clone(), self.macros.clone(), self.changed));
        Ok(())
    }

    fn abandon(&mut self) -> Result<(), String> {
        if let Some((document, name, about, macros, changed)) = self.kept.take() {
            self.document = document;
            self.name = name;
            self.about = about;
            self.macros = macros;
            self.changed = changed;
        }
        Ok(())
    }
}

/// An instance running in a host, reached through the controller's socket for clients. Each
/// edit is a request, answered with the patch after it.
pub struct LiveSession {
    stream: calmsynth_protocol::socket::UnixStream,
    frames: calmsynth_protocol::Frames,
    pub connected: calmsynth_protocol::Connected,
    next: u64,
    /// Where the instance saved its patch when a batch began.
    kept: Option<PathBuf>,
}

impl LiveSession {
    /// Connects, and takes the instance named, by the controller's name for it, its patch's
    /// name, or its hello's; or the only one.
    pub fn connect(name: Option<&str>) -> Result<Self, String> {
        let path = calmsynth_protocol::client_socket_path()
            .ok_or("there is no local application data to find the controller in")?;
        Self::connect_at(&path, name)
    }

    fn connect_at(path: &Path, name: Option<&str>) -> Result<Self, String> {
        let (stream, frames, instances) = Self::instances_at(path)?;
        let chosen = match name {
            Some(name) => instances.into_iter().find(|c| {
                let name = name.trim();
                c.name.eq_ignore_ascii_case(name)
                    || c.instance == name
                    || c.patch.patch.name.as_deref().is_some_and(|n| n.eq_ignore_ascii_case(name))
            }),
            None if instances.len() == 1 => instances.into_iter().next(),
            None if instances.is_empty() => {
                return Err("no instance is connected to the controller".into());
            }
            None => {
                let names: Vec<_> = instances.iter().map(|c| format!("\"{}\"", c.name)).collect();
                return Err(format!("say which instance with --instance; there are {}", names.join(", ")));
            }
        }
        .ok_or_else(|| format!("no instance is called \"{}\"", name.unwrap_or_default()))?;
        Ok(Self { stream, frames, connected: chosen, next: 1, kept: None })
    }

    /// Every instance connected to the controller, and the connection that asked.
    #[allow(clippy::type_complexity)]
    pub fn instances()
    -> Result<(calmsynth_protocol::socket::UnixStream, calmsynth_protocol::Frames, Vec<calmsynth_protocol::Connected>), String> {
        let path = calmsynth_protocol::client_socket_path()
            .ok_or("there is no local application data to find the controller in")?;
        Self::instances_at(&path)
    }

    #[allow(clippy::type_complexity)]
    fn instances_at(
        path: &Path,
    ) -> Result<(calmsynth_protocol::socket::UnixStream, calmsynth_protocol::Frames, Vec<calmsynth_protocol::Connected>), String> {
        use calmsynth_protocol::{FromClient, PROTOCOL, ToClient};
        let mut stream = calmsynth_protocol::socket::UnixStream::connect(path).map_err(|_| {
            "the controller is not listening; open CalmSynth in Lightspeed, or use --patch for a file".to_string()
        })?;
        stream.set_read_timeout(Some(std::time::Duration::from_secs(10))).map_err(|e| e.to_string())?;
        let mut frames = calmsynth_protocol::Frames::new();
        send(&mut stream, &FromClient::ClientHello { protocol: PROTOCOL })?;
        match receive(&mut stream, &mut frames)? {
            ToClient::Instances { instances } => Ok((stream, frames, instances)),
            ToClient::Refused { error } => Err(error),
            ToClient::Reply { .. } => Err("the controller answered what was not asked".into()),
        }
    }
}

fn send(stream: &mut calmsynth_protocol::socket::UnixStream, message: &calmsynth_protocol::FromClient) -> Result<(), String> {
    use std::io::Write;
    stream.write_all(&calmsynth_protocol::frame(message)).map_err(|error| format!("the controller went: {error}"))
}

fn receive(
    stream: &mut calmsynth_protocol::socket::UnixStream,
    frames: &mut calmsynth_protocol::Frames,
) -> Result<calmsynth_protocol::ToClient, String> {
    use std::io::Read;
    let mut buffer = vec![0u8; 64 * 1024];
    loop {
        if let Some(message) = frames.next::<calmsynth_protocol::ToClient>() {
            return message.map_err(|error| error.to_string());
        }
        let read = stream.read(&mut buffer).map_err(|error| format!("the controller did not answer: {error}"))?;
        if read == 0 {
            return Err("the controller went".into());
        }
        frames.push(&buffer[..read]);
    }
}

impl LiveSession {
    /// Sends a command and waits for its reply, taking up the patch that comes with it.
    fn ask(&mut self, command: Command) -> Result<calmsynth_protocol::Reply, String> {
        use calmsynth_protocol::{FromClient, ToClient};
        let id = self.next;
        self.next += 1;
        send(&mut self.stream, &FromClient::Request { instance: self.connected.instance.clone(), id, command })?;
        loop {
            match receive(&mut self.stream, &mut self.frames)? {
                ToClient::Reply { reply, patch, .. } if reply.id == id => {
                    self.connected.patch = patch;
                    return match reply.error.clone() {
                        Some(error) => Err(error),
                        None => Ok(reply),
                    };
                }
                ToClient::Refused { error } => return Err(error),
                _ => {}
            }
        }
    }
}

impl Session for LiveSession {
    fn patch(&self) -> Patch {
        self.connected.patch.patch.clone()
    }

    fn apply(&mut self, command: Command) -> Result<Option<u32>, String> {
        self.ask(command).map(|reply| reply.made)
    }

    fn apply_saying(&mut self, command: Command) -> Result<(Option<u32>, Vec<String>), String> {
        self.ask(command).map(|reply| (reply.made, reply.said))
    }

    fn read_table(&mut self, module: u32, frame: Option<u32>) -> Result<calmsynth_protocol::TableReading, String> {
        self.ask(Command::ReadTable { module, frame })?.table.ok_or_else(|| "the instance read no table".to_string())
    }

    fn document(&mut self) -> Result<Document, String> {
        let path = std::env::temp_dir().join(format!("calmsynth-live-{}.calmsynth", std::process::id()));
        self.apply(Command::SavePatch { path: path.to_string_lossy().into_owned() })?;
        let text =
            std::fs::read_to_string(&path).map_err(|error| format!("could not read what the instance saved: {error}"));
        let _ = std::fs::remove_file(&path);
        calmsynth_patchfile::load(&calmsynth_patchfile::from_text(&text?)?)
    }

    fn rate(&self) -> Option<u32> {
        self.connected.info.as_ref().map(|info| info.sample_rate.round() as u32).filter(|&rate| rate > 0)
    }

    /// Every macro the patch reads, as its module gives it out where the host has it now: -1
    /// to 1 where its range says, and at the bottom of its range where the host has it at 0,
    /// which `info` leaves out.
    fn macros(&self) -> Vec<(usize, f32)> {
        let host = |number: u32| {
            self.connected
                .info
                .as_ref()
                .and_then(|info| info.macros.iter().find(|m| m.number == number).map(|m| m.value))
        };
        let mut read: Vec<(usize, f32)> = Vec::new();
        for module in &self.connected.patch.patch.modules {
            if module.kind != "macro" {
                continue;
            }
            let number = module.settings.iter().find_map(|setting| match setting.value {
                calmsynth_protocol::SettingValue::Whole { value, .. } if setting.name == "macro" => {
                    u32::try_from(value).ok()
                }
                _ => None,
            });
            let bipolar = module.settings.iter().any(|setting| {
                setting.name == "range"
                    && matches!(setting.value, calmsynth_protocol::SettingValue::Choice { chosen: 1, .. })
            });
            let Some(number) = number else { continue };
            if read.iter().any(|&(n, _)| n == number as usize) {
                continue;
            }
            let value = host(number).unwrap_or(0.0);
            read.push((number as usize, if bipolar { 2.0 * value - 1.0 } else { value }));
        }
        read
    }

    fn finish(&mut self) -> Result<(), String> {
        if let Some(path) = self.kept.take() {
            let _ = std::fs::remove_file(path);
        }
        Ok(())
    }

    /// The instance saves its patch to a file of its own, which a refused batch loads back:
    /// each edit is carried out as it is asked, so the patch is put back rather than held back.
    fn begin(&mut self) -> Result<(), String> {
        let path = std::env::temp_dir().join(format!("calmsynth-batch-{}-{}.calmsynth", std::process::id(), self.next));
        self.apply(Command::SavePatch { path: path.to_string_lossy().into_owned() })?;
        self.kept = Some(path);
        Ok(())
    }

    fn abandon(&mut self) -> Result<(), String> {
        let Some(path) = self.kept.take() else {
            return Ok(());
        };
        let loaded = self.apply(Command::LoadPatch { path: path.to_string_lossy().into_owned() });
        let _ = std::fs::remove_file(&path);
        loaded.map(|_| ())
    }
}

#[cfg(test)]
mod tests {
    use std::io::{Read, Write};

    use calmsynth_protocol::{FromClient, ToClient};

    use super::*;

    /// A controller played by the test: it answers the hello with one instance whose patch is
    /// the saw patch, and each request with a reply and that patch at the next revision.
    fn controller(path: PathBuf, refused: u64) -> std::thread::JoinHandle<Vec<FromClient>> {
        let listener = calmsynth_protocol::socket::UnixListener::bind(&path).unwrap();
        std::thread::spawn(move || {
            let (mut stream, _) = listener.accept().unwrap();
            let mut frames = calmsynth_protocol::Frames::new();
            let mut heard = Vec::new();
            let mut patch = calmsynth_editing::patch_message(&calmsynth_editing::saw_patch(), None, 0, 0);
            let mut buffer = [0u8; 4096];
            loop {
                while let Some(message) = frames.next::<FromClient>() {
                    let message = message.unwrap();
                    let answer = match &message {
                        FromClient::ClientHello { .. } => ToClient::Instances {
                            instances: vec![calmsynth_protocol::Connected {
                                instance: "a".into(),
                                name: "Bass".into(),
                                patch: patch.clone(),
                                info: None,
                            }],
                        },
                        FromClient::Request { id, .. } => {
                            patch.revision += 1;
                            ToClient::Reply {
                                instance: "a".into(),
                                reply: calmsynth_protocol::Reply {
                                    id: *id,
                                    revision: patch.revision,
                                    error: (*id == refused).then(|| "refused".to_string()),
                                    made: None,
                                    table: None,
                                    said: Vec::new(),
                                    read: None,
                                },
                                patch: patch.clone(),
                            }
                        }
                    };
                    heard.push(message);
                    stream.write_all(&calmsynth_protocol::frame(&answer)).unwrap();
                }
                match stream.read(&mut buffer) {
                    Ok(0) | Err(_) => return heard,
                    Ok(read) => frames.push(&buffer[..read]),
                }
            }
        })
    }

    #[test]
    fn a_live_instance_is_found_by_name_and_answers_each_request() {
        let path = std::env::temp_dir().join(format!("calmsynth-cli-{}.sock", std::process::id()));
        let _ = std::fs::remove_file(&path);
        let controller = controller(path.clone(), 2);
        let mut session = LiveSession::connect_at(&path, Some("bass")).unwrap();
        assert_eq!(session.connected.name, "Bass");
        let command = Command::SetRest { module: 2, port: 0, value: 12.0 };
        assert_eq!(session.apply(command.clone()), Ok(None));
        assert_eq!(session.connected.patch.revision, 1);
        assert_eq!(session.apply(Command::StopNotes), Err("refused".into()));
        drop(session);
        let heard = controller.join().unwrap();
        let _ = std::fs::remove_file(&path);
        assert_eq!(heard[1], FromClient::Request { instance: "a".into(), id: 1, command });
    }

    #[test]
    fn a_live_batch_abandoned_loads_back_the_patch_saved_when_it_began() {
        let path = std::env::temp_dir().join(format!("calmsynth-cli-abandon-{}.sock", std::process::id()));
        let _ = std::fs::remove_file(&path);
        let controller = controller(path.clone(), 3);
        let mut session = LiveSession::connect_at(&path, None).unwrap();
        session.begin().unwrap();
        let edit = Command::SetRest { module: 2, port: 0, value: 12.0 };
        assert_eq!(session.apply(edit.clone()), Ok(None));
        assert_eq!(session.apply(edit), Err("refused".into()));
        session.abandon().unwrap();
        drop(session);
        let heard = controller.join().unwrap();
        let _ = std::fs::remove_file(&path);
        let command = |message: &FromClient| match message {
            FromClient::Request { command, .. } => command.clone(),
            other => panic!("not a request: {other:?}"),
        };
        let (Command::SavePatch { path: saved }, Command::LoadPatch { path: loaded }) =
            (command(&heard[1]), command(&heard[4]))
        else {
            panic!("heard {heard:?}");
        };
        assert_eq!(saved, loaded);
        assert_eq!(heard.len(), 5);
    }

    /// A module replaced takes a new number, and a patch saved and read back is numbered afresh,
    /// as a live instance's copy is: a command made against the copy is turned back by name.
    #[test]
    fn a_command_on_the_copy_reaches_the_module_of_that_name_in_the_instance() {
        let mut document = calmsynth_editing::saw_patch();
        let instance = calmsynth_editing::patch_message(&document, None, 0, 0).patch;
        let va = instance.modules.iter().find(|m| m.name == "waves1").unwrap().id;
        calmsynth_editing::edit(&mut document, Command::Replace { module: va, module_kind: "wavetable".into() })
            .unwrap();
        let instance = calmsynth_editing::patch_message(&document, None, 0, 0).patch;
        let text = calmsynth_patchfile::to_text(&calmsynth_patchfile::save(&document, None));
        let read = calmsynth_patchfile::load(&calmsynth_patchfile::from_text(&text).unwrap()).unwrap();
        let copy = calmsynth_editing::patch_message(&read, None, 0, 0).patch;
        let id = |patch: &Patch| patch.modules.iter().find(|m| m.kind == "wavetable").unwrap().id;
        assert_ne!(id(&copy), id(&instance), "the copy is numbered as the instance is, so this tests nothing");
        let command = Command::SetRest { module: id(&copy), port: 2, value: 0.5 };
        assert_eq!(
            to_instance(&copy, &instance, command),
            Ok(Command::SetRest { module: id(&instance), port: 2, value: 0.5 })
        );
        assert_eq!(to_instance(&copy, &instance, Command::StopNotes), Ok(Command::StopNotes));
    }

    #[test]
    fn a_patch_file_keeps_its_macros_through_edits_and_a_batch_abandoned() {
        let path = std::env::temp_dir().join(format!("calmsynth-cli-macros-{}.calmsynth", std::process::id()));
        let mut session = FileSession::new(&path, calmsynth_editing::default_patch());
        session.document.add(calmsynth_engine::modules::Macro::new(0));
        session.set_macros(&[(1, 0.7), (9, 0.3)]);
        session.finish().unwrap();
        let saved = calmsynth_patchfile::from_text(&std::fs::read_to_string(&path).unwrap()).unwrap();
        assert_eq!(saved.macros(), [(1, 0.7)], "only the macros the patch reads");

        let mut session = FileSession::open(&path).unwrap();
        assert_eq!(session.macros(), [(1, 0.7)]);
        session.begin().unwrap();
        session.set_macros(&[(1, 0.1)]);
        session.abandon().unwrap();
        assert_eq!(session.macros(), [(1, 0.7)], "a batch abandoned puts them back");
        let _ = std::fs::remove_file(&path);
    }
}
