# CalmSynth
This is an accessible semimodular synthesizer. It is designed as a CLAP plugin and can be used in REAPER.

It is a hybrid synthesizer, which for the purposes of this readme means roughly "everything". Wavetables, FM, physical modeling, sampling, additive, and an ungodly number of effects are included. There is also a mini programming language so you can code your own modules, if you so desire.

It has its own preset format, and also imports Serum and surge XT presets. Serum2 is not supported. DX7 SysEx files are also directly loadable.

You'll need [Lightspeed](https://github.com/CalmComputers/LSCS) to use this. Once it is installed, do:
* git submodule init --update for the Airwindows stuff
* powershell ./build-clap.ps1
* cargo build --release -p calmsynth-cli for the command line, which the controller packages alongside itself
* dotnet build controller

If your Lightspeed is set up correctly then you will get an automatic install, otherwise you may have to run the LSI yourself.

The final step is to download the collection of [factory patches](https://github.com/RoryMichie/CalmSynth-Factory) if you would like them. Operation instructions are available in this repository under book/.

## On macOS

CalmSynth also builds on the Mac, as a CLAP, a VST3 and an Audio Unit, with Lightspeed's Mac build (the macos-port branch of the Lightspeed fork) running the controller. You need Rust, the .NET 10 SDK, and CMake and Ninja (`brew install cmake ninja`). Then:
* git submodule update --init for the Airwindows stuff
* ./build-mac.sh, which builds the plugins into build/ (CalmSynth.clap, CalmSynth.vst3, CalmSynth.component) and the command line into target/release/calmsynth; --universal builds them for Intel Macs too
* dotnet build controller

Once Lightspeed installs the controller, it copies the three plugins into ~/Library/Audio/Plug-Ins, where Logic, Live, REAPER and the rest look, and replaces them when the controller is updated. To try the plugins without the controller, ./build-mac.sh --install copies them there itself. The Audio Unit is an instrument (CalmSynth) and an effect (CalmSynth Effect), from CalmComputers.

Good luck and have fun sound designing!