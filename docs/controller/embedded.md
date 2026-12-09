# The controller built into another program

A program that hosts instances of CalmSynth itself can show their patch trees in its own window, with every command the controller has (Rory, 9 December 2026, for Music Editor, kb/repos/musiceditor, which has an instance on every track). It does so by referencing the controller's assembly, not by a controller of its own: `EmbeddedController` (controller/CalmSynth/EmbeddedController.cs) is the one public class it uses.

## 1. What is shared, and what is not

The program's build references controller/CalmSynth/Lightspeed.CalmSynth.csproj privately, so its package carries a copy of the controller's assembly and, as the controller's build carries them, the plugin (clap\CalmSynth.clap) and the command line (calmsynth.exe). `EmbeddedController.PluginPath` is that plugin, and is the one the program should load: the trees and the instances they show are then one build, and speak one protocol, whatever CalmSynth is installed beside it. A program built against an older CalmSynth keeps working, with that CalmSynth, until it is built again.

The copy is loaded in the program's own load context, apart from the controller proper's. Nothing is shared between them at run time:

* It listens on a socket of its own, which the program names. Its instances are told of it, and each told what to call itself, by the environment (docs/plugin/clap.md, section 8): `EmbeddedController.Expect(name)` just before each instance is made. No instance of the program's reaches the controller proper, so none is listed there or reached by the command line's `--live`, and none of a host's, such as REAPER's, reaches the program.
* Its settings are a document of the program's, under a key the program gives: the shell keeps one object for each key, and the controller proper's is of its own assembly's type. So the folders and choices set in the controller are set again here. The shell drops a program's own settings document when it reloads the program, and not this one, whose key it does not know: the built-in controller drops it itself when the program's instance closes, and drops and reads again one it finds left by an assembly since replaced. Without that, a new version of the program fails to start, on a cast from the old assembly's type to its own.
* It serves no clients.

## 2. Where the trees are

The controller proper makes a tree for an instance as it arrives. Built in (`Instance`'s `embedded`), an instance arrives with none, and the program says where each goes: `Show(name, container, treeName)` makes the instance's tree in a container, the window or a dialog, taking it from wherever it was, and after it the trees of the flows opened from it; `Hide(name)` takes them away and leaves the instance connected. A tree keeps the line its cursor was on through both (`PatchView.MoveTree`, `_leftOn`). The name given to `Show` is the tree's name whatever its patch is called (`PatchView.TreeName`), where the controller proper names a tree for its patch: Music Editor's are "Instrument" and "Effect". A flow opened from a tree opens beside it, in the same container.

A tree's commands are the tree's own (`PatchTree.Commands`), so they answer only while a tree is where the player is, ahead of any of the program's on the same keys.

A widget made in a window while a dialog is open is made in the dialog's layer and goes with it, so a program moving a tree back to its window does so once the dialog has closed.

## 3. Tests

The controller's own suite covers the controller proper, which this leaves as it was. Music Editor's `CalmSynthsTreeIsATabAway` goes the whole way: CalmDAW with no device, the plugin, the socket, and the tree read in the window, in a dialog, and in the window again.
