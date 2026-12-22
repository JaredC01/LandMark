# SoundTouch (pitch for client audio)

LandMark changes a client's pitch with [SoundTouch](https://www.surina.net/soundtouch/) 2.3.3 by Olli Parviainen,
used through its C API (`soundtouch_*` functions). SoundTouch is licensed under the GNU Lesser General Public
License 2.1 (`COPYING.TXT`). LandMark itself stays under its own MIT license.

SoundTouch ships as its own library file beside LandMark, never built into LandMark's executable, so you can replace
it with your own build: put a compatible SoundTouch 2.3.x C library with the same file name in its place.

| System | File | Where LandMark has it | SHA-256 |
|---|---|---|---|
| Windows x64 | `win-x64/SoundTouchDLL_x64.dll` | beside `LandMark.exe` | `33caafa82b5e89e66d2ca4f9e2137aae1a1e2693f119c62236295878c61406ea` |
| macOS (Apple silicon) | `osx-arm64/libSoundTouchDLL.dylib` | `LandMark.app/Contents/MacOS` | `bdf2cd1fa7eb26e75e897825646beb6148161dd11209506531b9f4ff8bb6ef21` |
| Linux x64 | `linux-x64/libSoundTouchDLL.so` | beside `LandMark` | `40748d305ea49edadfec8b7b42e839f320e60e05530ebb2fcc9d3439b6c813bc` |

The macOS file is re-signed (ad hoc) with the rest of `LandMark.app`, so its bytes differ from the table there.

## Source

- **Included here:** `soundtouch-2.3.3.tar.gz`, SoundTouch's complete source for all three files, also attached to
  every LandMark release. It is the official download from `https://www.surina.net/soundtouch/soundtouch-2.3.3.tar.gz`
  (SHA-256 `43b23dfac2f64a3aff55d64be096ffc7b73842c3f5665caff44975633a975a99`), with the same files as the `2.3.3` tag
  at `https://codeberg.org/soundtouch/soundtouch`.
- **Windows:** the official prebuilt `SoundTouchDLL_x64.dll` from `soundtouch_dll-2.3.3.zip` on the SoundTouch site,
  unchanged.
- **macOS and Linux:** built from the official source above, unmodified.

macOS (Apple silicon, CMake):

```sh
cmake -S soundtouch -B build -DCMAKE_BUILD_TYPE=Release -DSOUNDTOUCH_DLL=ON -DBUILD_SHARED_LIBS=OFF \
  -DCMAKE_OSX_ARCHITECTURES=arm64 -DCMAKE_OSX_DEPLOYMENT_TARGET=13.0
cmake --build build --target SoundTouchDLL
```

Linux x64 (GCC; the same options as SoundTouch's CMake build, with the C++ runtime linked in so the file runs on
any recent distribution):

```sh
cd soundtouch
g++ -std=c++17 -O3 -ffast-math -march=x86-64 -mtune=generic -fPIC -fvisibility=hidden \
  -DSOUNDTOUCH_FLOAT_SAMPLES -DDLL_EXPORTS -Iinclude -shared -Wl,-soname,libSoundTouchDLL.so \
  -static-libstdc++ -static-libgcc -o libSoundTouchDLL.so source/SoundTouchDLL/SoundTouchDLL.cpp \
  source/SoundTouch/{AAFilter,BPMDetect,cpu_detect_x86,FIFOSampleBuffer,FIRFilter,InterpolateCubic,InterpolateLinear,InterpolateShannon,mmx_optimized,PeakFinder,RateTransposer,SoundTouch,sse_optimized,TDStretch}.cpp
strip --strip-unneeded libSoundTouchDLL.so
```

The Linux file needs glibc 2.38 or later.
