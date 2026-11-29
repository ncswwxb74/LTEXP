#!/usr/bin/env bash
set -euo pipefail
here=$(cygpath -u "$LTEXP_HEADLESS")
upstream=$(cygpath -u "$LTEXP_UPSTREAM")
src="$upstream/ltfs"
out="$here/out"
mkdir -p "$upstream/headless/inc/fuse" "$out"
cp "$here"/fuse{,_opt}.h "$upstream/headless/inc/fuse/"
cd "$src"
flags='-std=gnu17 -Dmingw_PLATFORM=1 -DHP_mingw_BUILD=1 -DHPE_mingw_BUILD=1 -D_FILE_OFFSET_BITS=64 -DWINVER=0x0601 -D_WIN32_WINNT=0x0601'
autoreconf -fi > autoreconf-headless.log 2>&1 || { tail -50 autoreconf-headless.log; exit 1; }
./configure --host=x86_64-w64-mingw32 --build=x86_64-w64-mingw32 \
  --with-winfsp="$upstream/headless" CFLAGS="$flags" > configure-headless.log 2>&1 || { tail -50 configure-headless.log; exit 1; }
(cd messages; for bundle in bin_libltfs internal_error driver_generic_file driver_ltotape; do
  ./make_message_src.sh "${bundle}_dat.o"
done)
make -C src/libltfs -j8
make -C src/tape_drivers/windows/ltotape -j8
common=(-DHAVE_CONFIG_H -D_GNU_SOURCE -DHPE_BUILD -I"$src" -I"$src/src" -I"$upstream/headless/inc/fuse")
read -ra pkgflags <<< "$(pkg-config --cflags libxml-2.0 icu-uc)"
gcc $flags "${common[@]}" "${pkgflags[@]}" -shared -DGENERIC_OEM_BUILD \
  -o "$out/libdriver-file.dll" src/tape_drivers/generic/file/filedebug_tc.c \
  -Lsrc/libltfs/.libs -lltfs -Lmessages -ldriver_generic_file -lws2_32
cp src/libltfs/.libs/libltfs.dll src/tape_drivers/windows/ltotape/.libs/libdriver-ltotape-win.dll "$out/"
gcc $flags "${common[@]}" "${pkgflags[@]}" -Wall -Wextra -municode \
  -o "$out/ltexp-headless.exe" "$here/headless.c" -Lsrc/libltfs/.libs -lltfs
cp messages/lib{bin_libltfs,internal_error,driver_generic_file,driver_ltotape}.dll "$out/"
queue=("$out/ltexp-headless.exe" "$out/libltfs.dll" "$out/libdriver-file.dll" "$out/libdriver-ltotape-win.dll" "$out"/lib{bin_libltfs,internal_error,driver_generic_file,driver_ltotape}.dll)
declare -A seen
for ((i=0; i<${#queue[@]}; i++)); do
  imports=$(objdump -p "${queue[i]}" | sed -n 's/.*DLL Name: //p')
  while IFS= read -r dll; do
    case "${dll,,}" in *winfsp*|msys-*) echo "Unexpected import $dll" >&2; exit 1;; esac
    if [[ -f /mingw64/bin/$dll && ! ${seen[$dll]+set} ]]; then
      seen[$dll]=1
      cp "/mingw64/bin/$dll" "$out/"
      queue+=("$out/$dll")
    fi
  done <<< "$imports"
done
cp -r "$upstream/licenses" "$out/"
