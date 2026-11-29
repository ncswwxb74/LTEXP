#!/usr/bin/env bash
set -euo pipefail
here=$(cygpath -u "$LTEXP_WRITER_PATH")
upstream=$(cygpath -u "$LTEXP_WRITER_UPSTREAM")
src="$upstream/ltfs"
out="$here/out"
if [[ "$LTEXP_WRITER_TEST" == 1 ]]; then out="$here/out-test"; fi
mkdir -p "$upstream/headless/inc/fuse" "$out"
cp "$here/../headless/"fuse{,_opt}.h "$upstream/headless/inc/fuse/"
cd "$src"
flags=(-std=gnu17 -Dmingw_PLATFORM=1 -DHP_mingw_BUILD=1 -DHPE_mingw_BUILD=1 -D_FILE_OFFSET_BITS=64 -DWINVER=0x0601 -D_WIN32_WINNT=0x0601)
autoreconf -fi > autoreconf-writer.log 2>&1 || { tail -50 autoreconf-writer.log; exit 1; }
./configure --host=x86_64-w64-mingw32 --build=x86_64-w64-mingw32 \
  --with-winfsp="$upstream/headless" CFLAGS="${flags[*]}" > configure-writer.log 2>&1 || { tail -50 configure-writer.log; exit 1; }
(cd messages; for bundle in bin_libltfs internal_error driver_generic_file driver_ltotape; do
  ./make_message_src.sh "${bundle}_dat.o"
done)
make -C src/libltfs -j8
make -C src/tape_drivers/windows/ltotape -j8
common=(-DHAVE_CONFIG_H -D_GNU_SOURCE -DHPE_BUILD -I"$src" -I"$src/src" -I"$upstream/headless/inc/fuse")
read -ra pkgflags <<< "$(pkg-config --cflags libxml-2.0 icu-uc)"
queue=("$out/ltexp-write.exe" "$out/libltfs.dll" "$out/libdriver-ltotape-win.dll")
if [[ "$LTEXP_WRITER_TEST" == 1 ]]; then
  flags+=(-DLTEXP_FILE_DRIVER)
  gcc "${flags[@]}" "${common[@]}" "${pkgflags[@]}" -shared -DGENERIC_OEM_BUILD \
    -o "$out/libdriver-file.dll" src/tape_drivers/generic/file/filedebug_tc.c \
    -Lsrc/libltfs/.libs -lltfs -Lmessages -ldriver_generic_file -lws2_32
  queue+=("$out/libdriver-file.dll")
fi
cp src/libltfs/.libs/libltfs.dll src/tape_drivers/windows/ltotape/.libs/libdriver-ltotape-win.dll "$out/"
gcc "${flags[@]}" "${common[@]}" "${pkgflags[@]}" -Wall -Wextra -Werror -municode \
  -o "$out/ltexp-write.exe" "$here/writer.c" -Lsrc/libltfs/.libs -lltfs
declare -A seen
for ((i=0; i<${#queue[@]}; i++)); do
  imports=$(objdump -p "${queue[i]}" | sed -n 's/.*DLL Name: //p')
  while IFS= read -r dll; do
    case "${dll,,}" in *winfsp*|msys-*) echo "Unexpected import $dll" >&2; exit 1;; esac
    candidate="/mingw64/bin/$dll"
    if [[ -f "messages/$dll" ]]; then candidate="messages/$dll"; fi
    if [[ -f "$candidate" && ! ${seen[$dll]+set} ]]; then
      seen[$dll]=1
      cp "$candidate" "$out/"
      queue+=("$out/$dll")
    fi
  done <<< "$imports"
done
cp -r "$upstream/licenses" "$out/"

