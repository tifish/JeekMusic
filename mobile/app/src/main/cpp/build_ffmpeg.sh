#!/usr/bin/env bash
set -euo pipefail

# Cross-compile LGPL audio-only FFmpeg static libraries (libavformat, libavcodec, libavutil)
# for Android arm64-v8a / x86_64. Works on both Linux CI and Windows (Git Bash + NDK make).

SRC_DIR="$1"
BUILD_DIR="$2"
PREFIX_DIR="$3"
NDK_DIR="$4"
ABI="$5"
API="$6"
MAKE_BIN="${7:-make}"

to_unix() {
    if command -v cygpath >/dev/null 2>&1; then
        cygpath -u "$1"
    else
        printf '%s' "$1"
    fi
}

to_mixed() {
    if command -v cygpath >/dev/null 2>&1; then
        cygpath -m "$1"
    else
        printf '%s' "$1"
    fi
}

SRC_U="$(to_unix "$SRC_DIR")"
SRC_M="$(to_mixed "$SRC_DIR")"
BUILD_U="$(to_unix "$BUILD_DIR")"
BUILD_M="$(to_mixed "$BUILD_DIR")"
PREFIX_U="$(to_unix "$PREFIX_DIR")"
PREFIX_M="$(to_mixed "$PREFIX_DIR")"
NDK_U="$(to_unix "$NDK_DIR")"
MAKE_U="$(to_unix "$MAKE_BIN")"

# Ensure standard Unix utilities are on PATH (needed when invoked from CMake on Windows)
export PATH="/usr/bin:/bin:$PATH"

case "$(uname -s)" in
    Linux*)  HOST_TAG="linux-x86_64"; EXE="" ;;
    Darwin*) HOST_TAG="darwin-x86_64"; EXE="" ;;
    *)       HOST_TAG="windows-x86_64"; EXE=".exe" ;;
esac

TOOLCHAIN_U="$NDK_U/toolchains/llvm/prebuilt/$HOST_TAG"
if [ ! -d "$TOOLCHAIN_U" ] && [ "$HOST_TAG" = "darwin-x86_64" ]; then
    TOOLCHAIN_U="$NDK_U/toolchains/llvm/prebuilt/darwin-arm64"
fi

case "$ABI" in
    arm64-v8a)
        FF_ARCH="aarch64"
        FF_CPU="armv8-a"
        TRIPLE="aarch64-linux-android"
        ASM_FLAGS="--enable-asm --enable-neon"
        ;;
    x86_64)
        FF_ARCH="x86_64"
        FF_CPU="x86-64"
        TRIPLE="x86_64-linux-android"
        ASM_FLAGS="--disable-x86asm"
        ;;
    *)
        echo "Unsupported ABI: $ABI" >&2
        exit 1
        ;;
esac

CONFIG_SIG="v1-${ABI}-${API}-n8.1.3-lgpl-audio-only"
STAMP="$PREFIX_U/.ffmpeg-stamp"

if [ -f "$STAMP" ] && [ "$(cat "$STAMP")" = "$CONFIG_SIG" ] && \
   [ -f "$PREFIX_U/lib/libavformat.a" ] && \
   [ -f "$PREFIX_U/lib/libavcodec.a" ] && \
   [ -f "$PREFIX_U/lib/libswresample.a" ] && \
   [ -f "$PREFIX_U/lib/libavutil.a" ]; then
    echo "FFmpeg ($ABI) up-to-date: $CONFIG_SIG"
    exit 0
fi

mkdir -p "$BUILD_U" "$BUILD_U/tmp" "$PREFIX_U"

# Create thin wrapper scripts in BUILD_U so clang always receives --target and --sysroot
# without quoting/path issues across Linux and Windows Git Bash.
CLANG_NATIVE="$(to_mixed "$TOOLCHAIN_U/bin/clang$EXE")"
SYSROOT_NATIVE="$(to_mixed "$TOOLCHAIN_U/sysroot")"
AR_M="$(to_mixed "$TOOLCHAIN_U/bin/llvm-ar$EXE")"
RANLIB_M="$(to_mixed "$TOOLCHAIN_U/bin/llvm-ranlib$EXE")"
NM_M="$(to_mixed "$TOOLCHAIN_U/bin/llvm-nm$EXE")"
STRIP_M="$(to_mixed "$TOOLCHAIN_U/bin/llvm-strip$EXE")"

CC_WRAP="$BUILD_U/cc-wrap.sh"
CC_WRAP_M="$BUILD_M/cc-wrap.sh"
cat > "$CC_WRAP" <<EOF
#!/usr/bin/env bash
exec "$CLANG_NATIVE" --target=${TRIPLE}${API} --sysroot="$SYSROOT_NATIVE" "\$@"
EOF
chmod +x "$CC_WRAP"

DECODERS="ape,wavpack,tak,wmav1,wmav2,wmapro,wmalossless,mpc7,mpc8,alac,flac,mp1,mp1float,mp2,mp2float,mp3,mp3float,aac,aac_fixed,aac_latm,vorbis,opus,amrnb,amrwb,pcm_s8,pcm_u8,pcm_s16le,pcm_s16be,pcm_s16le_planar,pcm_s24le,pcm_s24be,pcm_s32le,pcm_s32be,pcm_f32le,pcm_f32be,pcm_f64le,pcm_f64be,pcm_alaw,pcm_mulaw,adpcm_ms,adpcm_ima_wav"
DEMUXERS="ape,wv,tak,asf,aiff,mpc,mpc8,mov,flac,mp3,ogg,wav,w64,matroska,aac,amr,caf"
PARSERS="tak,mpegaudio,flac,aac,aac_latm,vorbis,opus"

JOBS=4
if command -v nproc >/dev/null 2>&1; then
    JOBS="$(nproc)"
elif [ -n "${NUMBER_OF_PROCESSORS:-}" ]; then
    JOBS="$NUMBER_OF_PROCESSORS"
fi

export TMPDIR="$BUILD_M/tmp"
# Prevent MSYS2 from mangling linker flags like -Wl,-z,...
export MSYS2_ARG_CONV_EXCL="-Wl,"

cd "$BUILD_U"

"$SRC_M/configure" \
    --prefix="$PREFIX_M" \
    --target-os=android \
    --arch="$FF_ARCH" \
    --cpu="$FF_CPU" \
    --enable-cross-compile \
    --cc="$CC_WRAP_M" \
    --cxx="$CC_WRAP_M" \
    --host-cc="$CC_WRAP_M" \
    --ar="$AR_M" \
    --ranlib="$RANLIB_M" \
    --nm="$NM_M" \
    --strip="$STRIP_M" \
    --enable-static \
    --disable-shared \
    --enable-pic \
    --disable-programs \
    --disable-doc \
    --disable-debug \
    --disable-symver \
    --disable-everything \
    --disable-autodetect \
    --disable-network \
    --disable-iconv \
    --disable-vulkan \
    --disable-avdevice \
    --disable-avfilter \
    --disable-swscale \
    --enable-swresample \
    --enable-avcodec \
    --enable-avformat \
    --enable-avutil \
    --enable-zlib \
    $ASM_FLAGS \
    --enable-demuxer="$DEMUXERS" \
    --enable-decoder="$DECODERS" \
    --enable-parser="$PARSERS" \
    --extra-cflags="-O2 -fPIC -ffunction-sections -fdata-sections -fvisibility=hidden" \
    --extra-ldflags="-Wl,-z,max-page-size=16384"

if command -v cygpath >/dev/null 2>&1; then
    SRC_PWD="$(cd "$SRC_U" && pwd)"
    sed -i "s|$SRC_PWD|$SRC_M|g" Makefile ffbuild/config.mak
fi

SHELL_M="$(to_mixed "$(command -v bash)")"
"$MAKE_U" SHELL="$SHELL_M" -j"$JOBS"
mkdir -p "$PREFIX_U/lib" "$PREFIX_U/include/libavutil"
cp -f \
    "$BUILD_U/libavformat/libavformat.a" \
    "$BUILD_U/libavcodec/libavcodec.a" \
    "$BUILD_U/libswresample/libswresample.a" \
    "$BUILD_U/libavutil/libavutil.a" \
    "$PREFIX_U/lib/"
cp -f "$BUILD_U/libavutil/avconfig.h" "$PREFIX_U/include/libavutil/avconfig.h"
printf '%s' "$CONFIG_SIG" > "$STAMP"
