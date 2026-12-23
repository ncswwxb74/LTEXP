#!/usr/bin/env bash
set -euo pipefail
here=$(cygpath -u "$LTEXP_FORMAT_PATH")
upstream=$(cygpath -u "$LTEXP_FORMAT_UPSTREAM")
src="$upstream/ltfs"
out="$here/out"
mkdir -p "$upstream/headless/inc/fuse" "$out"
cp "$here/fuse.h" "$here/../headless/fuse_opt.h" "$upstream/headless/inc/fuse/"
cd "$src"
flags=(-std=gnu17 -Dmingw_PLATFORM=1 -DHP_mingw_BUILD=1 -DHPE_mingw_BUILD=1 -D_FILE_OFFSET_BITS=64 -DWINVER=0x0601 -D_WIN32_WINNT=0x0601)
autoreconf -fi > autoreconf-format.log 2>&1 || { tail -50 autoreconf-format.log; exit 1; }
./configure --host=x86_64-w64-mingw32 --build=x86_64-w64-mingw32 \
  --with-winfsp="$upstream/headless" CFLAGS="${flags[*]}" > configure-format.log 2>&1 || { tail -50 configure-format.log; exit 1; }
(cd messages; for bundle in bin_libltfs internal_error bin_mkltfs driver_ltotape; do
  ./make_message_src.sh "${bundle}_dat.o"
done)
make -C src/libltfs -j8
make -C src/tape_drivers/windows/ltotape -j8
make -C src/utils mkltfs.exe -j8
cp src/utils/.libs/mkltfs.exe "$out/ltexp-format.exe"
cp src/libltfs/.libs/libltfs.dll src/tape_drivers/windows/ltotape/.libs/libdriver-ltotape-win.dll "$out/"
cp "$here/ltfs.conf" "$out/"
queue=("$out/ltexp-format.exe" "$out/libltfs.dll" "$out/libdriver-ltotape-win.dll" "$out"/lib{bin_libltfs,internal_error,bin_mkltfs,driver_ltotape}.dll)
cp messages/lib{bin_libltfs,internal_error,bin_mkltfs,driver_ltotape}.dll "$out/"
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
