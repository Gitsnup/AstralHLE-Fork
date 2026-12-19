#!/bin/sh
# Builds the headless harness and runs an IPA through the core.
# Usage: sh run_ipa_harness.sh <game.ipa> [max_instructions] [--dir <extract_dir>]
# Needs zlib headers. If they are not in the default include path, set
# ZLIB_INC and ZLIB_LIB (e.g. ZLIB_INC=$HOME/zlib/include ZLIB_LIB=$HOME/zlib/lib).
set -e
SRC=../app_old/src/main/cpp
CXX=${CXX:-g++}
ZINC=${ZLIB_INC:-}
ZLIB=${ZLIB_LIB:-}
$CXX -std=c++17 -O2 -Wall -Wextra -Wno-unused-parameter $ZINC -I$SRC \
  $SRC/cpu.cpp $SRC/macho.cpp $SRC/core.cpp $SRC/core_run.cpp $SRC/hle.cpp $SRC/objc.cpp $SRC/objc_util.cpp $SRC/objc_hle.cpp $SRC/objc_hle_ui.cpp $SRC/objc_hle_data.cpp $SRC/objc_hle_audio.cpp $SRC/objc_hle_runtime.cpp $SRC/uikit.cpp $SRC/uikit_install.cpp $SRC/uikit_methods.cpp $SRC/uikit_render.cpp $SRC/nib.cpp $SRC/gles.cpp \
  ipa_harness.cpp $ZLIB -lz -o /tmp/astral_ipa_harness
exec /tmp/astral_ipa_harness "$@"
