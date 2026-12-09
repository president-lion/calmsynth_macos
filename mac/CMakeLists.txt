# The macOS build: CalmSynth as CLAP, VST3 and Audio Unit (v2), through clap-wrapper. Windows
# keeps build-clap.ps1. Run by build-mac.sh, which first builds the Rust plugin as a static
# library and passes it in CALMSYNTH_STATIC:
#
#   cmake -S mac -B build/mac -G Ninja -DCMAKE_BUILD_TYPE=Release -DCALMSYNTH_STATIC=<lib>.a
#   cmake --build build/mac
#
# The plugins land in build/mac/assets (CalmSynth.clap, .vst3 and .component). clap-wrapper,
# the CLAP headers, the VST3 SDK and Apple's AudioUnitSDK are downloaded at configure time.
cmake_minimum_required(VERSION 3.21)
set(CMAKE_OSX_DEPLOYMENT_TARGET "11.0" CACHE STRING "Oldest macOS the plugins run on")
project(calmsynth VERSION 0.1.0 LANGUAGES C CXX OBJC OBJCXX)
set(CMAKE_CXX_STANDARD 17)

if (NOT APPLE)
  message(FATAL_ERROR "mac/CMakeLists.txt is the macOS build; on Windows use build-clap.ps1")
endif()
if (NOT CALMSYNTH_STATIC)
  message(FATAL_ERROR "Give CALMSYNTH_STATIC, the Rust plugin built as a static library (build-mac.sh does)")
endif()

include(FetchContent)
FetchContent_Declare(clap-wrapper
  GIT_REPOSITORY https://github.com/free-audio/clap-wrapper.git
  GIT_TAG v0.18.0
  GIT_SHALLOW TRUE)
set(CLAP_WRAPPER_DOWNLOAD_DEPENDENCIES TRUE CACHE BOOL "" FORCE)
FetchContent_MakeAvailable(clap-wrapper)

# The Rust plugin, and what the Rust standard library and the Airwindows C++ in it need.
add_library(calmsynth_rust STATIC IMPORTED)
set_target_properties(calmsynth_rust PROPERTIES IMPORTED_LOCATION ${CALMSYNTH_STATIC})
add_library(calmsynth_impl INTERFACE)
target_link_libraries(calmsynth_impl INTERFACE calmsynth_rust clap clap-wrapper-extensions
  "-framework CoreFoundation" "-framework Security" "-framework SystemConfiguration" c++ iconv)

make_clapfirst_plugins(
  TARGET_NAME calmsynth
  IMPL_TARGET calmsynth_impl
  OUTPUT_NAME "CalmSynth"
  ENTRY_SOURCE ${CMAKE_CURRENT_SOURCE_DIR}/entry.cpp
  BUNDLE_IDENTIFIER "com.calmcomputers.calmsynth"
  BUNDLE_VERSION ${PROJECT_VERSION}
  COPY_AFTER_BUILD FALSE
  PLUGIN_FORMATS CLAP VST3 AUV2
  ASSET_OUTPUT_DIRECTORY ${CMAKE_BINARY_DIR}/assets)
