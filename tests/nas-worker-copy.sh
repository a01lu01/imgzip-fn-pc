#!/usr/bin/env bash
set -euo pipefail

root=${1:-$(cd "$(dirname "$0")/.." && pwd)}
worker="$root/worker/nas-worker.sh"
tmp=$(mktemp -d)
trap 'status=$?; if [ "$status" -ne 0 ]; then echo "Test artifacts: $tmp" >&2; else rm -rf "$tmp"; fi' EXIT

mkdir -p "$tmp/home/bin" "$tmp/home/.cache/imgzip/jobs"
cat > "$tmp/home/bin/caesiumclt" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
if [ "${1:-}" = "--version" ]; then echo "caesiumclt fixture"; exit 0; fi
out=''
src=''
fmt=''
while [ "$#" -gt 0 ]; do
  case "$1" in
    -o) out=$2; shift 2;;
    --format) fmt=$2; shift 2;;
    --threads|-q|--max-size|--long-edge|--short-edge|--width|--height) shift 2;;
    -*) shift;;
    *) src=$1; shift;;
  esac
done
[ -n "$out" ] && [ -n "$src" ]
if [ -n "${IMGZIP_ARG_LOG:-}" ]; then printf '%s|%s\n' "$(basename -- "$src")" "$fmt" >> "$IMGZIP_ARG_LOG"; fi
: > "$out/$(basename -- "$src")"
EOF
chmod +x "$tmp/home/bin/caesiumclt"
if ! command -v setsid >/dev/null 2>&1; then
  printf '#!/usr/bin/env bash\nexec "$@"\n' > "$tmp/home/bin/setsid"
  chmod +x "$tmp/home/bin/setsid"
fi

run_worker() {
  local source=$1 recurse=$2 copy=$3 dry=$4 id=$5
  local job="$tmp/home/.cache/imgzip/jobs/$id"
  mkdir -p "$job"
  local source_b64
  source_b64=$(printf '%s' "$source" | base64 | tr -d '\r\n')
  HOME="$tmp/home" MODE=execute JOB_ID="$id" SOURCES_B64="$source_b64" FORMAT=keep QUALITY=90 \
    RESIZE=none PIXELS=0 MAX_SIZE=0 THREADS=1 LOSSLESS=false NO_UPSCALE=true RECURSE="$recurse" \
    COPY_SKIPPED="$copy" DRY_RUN="$dry" bash "$worker" >"$job/out.events" 2>"$job/err.log"
}

basic="$tmp/basic"
mkdir -p "$basic/sub"
printf 'image' > "$basic/one.jpg"
printf 'note' > "$basic/note.txt"
printf 'cache' > "$basic/Thumbs.db"
printf 'hidden' > "$basic/.hidden.txt"
printf 'nested' > "$basic/sub/nested.txt"
symlink_created=false
if ln -s note.txt "$basic/link.txt" 2>/dev/null && [ -L "$basic/link.txt" ]; then symlink_created=true; fi
touch -t 202001020304.05 "$basic/note.txt"
before_mtime=$(stat -c %Y "$basic/note.txt")
run_worker "$basic" false true false 00000000000000000000000000000011
output="${basic}_compressed"
[ -f "$output/one.jpg" ] || { echo 'FAIL missing compressed image' >&2; exit 1; }
[ -f "$output/note.txt" ] || { echo 'FAIL missing copied note' >&2; exit 1; }
[ -f "$output/Thumbs.db" ] && [ -f "$output/.hidden.txt" ] || { echo 'FAIL ordinary hidden files missing' >&2; exit 1; }
[ ! -e "$output/sub/nested.txt" ] || { echo 'FAIL non-recursive copy entered subdirectory' >&2; exit 1; }
[ "$symlink_created" != true ] || [ ! -e "$output/link.txt" ] || { echo 'FAIL symlink was copied' >&2; exit 1; }
after_mtime=$(stat -c %Y "$output/note.txt")
[ "$after_mtime" = "$before_mtime" ] || { echo 'FAIL copied mtime changed' >&2; exit 1; }
grep -q '"type":"copy"' "$tmp/home/.cache/imgzip/jobs/00000000000000000000000000000011/out.events"

recursive="$tmp/recursive"
mkdir -p "$recursive/sub"
printf 'image' > "$recursive/one.jpg"
printf 'nested' > "$recursive/sub/nested.txt"
run_worker "$recursive" true true false 00000000000000000000000000000012
[ -f "${recursive}_compressed/sub/nested.txt" ] || { echo 'FAIL recursive copied file missing' >&2; exit 1; }

dry_source="$tmp/dry"
mkdir -p "$dry_source"
printf 'image' > "$dry_source/one.jpg"
printf 'sidecar' > "$dry_source/sidecar.raw"
run_worker "$dry_source" false true true 00000000000000000000000000000013
[ ! -e "${dry_source}_compressed" ] || { echo 'FAIL dry run created output' >&2; exit 1; }
grep -q '"copyTotal":1' "$tmp/home/.cache/imgzip/jobs/00000000000000000000000000000013/out.events"

copy_only="$tmp/copy-only"
mkdir -p "$copy_only"
printf 'video' > "$copy_only/video.mov"
run_worker "$copy_only" false true false 00000000000000000000000000000014
[ -f "${copy_only}_compressed/video.mov" ] || { echo 'FAIL copy-only output missing' >&2; exit 1; }
grep -q '"state":"succeeded"' "$tmp/home/.cache/imgzip/jobs/00000000000000000000000000000014/out.events"

echo 'PASS nas-worker copy other files'

# 验证 resolve 解析无空格 path=、缩进节名、CRLF 与尾随空白
smb_conf="$tmp/smb.conf"
printf '  [Photos]  \r\n   path=/vol1/photo   \r\n' > "$smb_conf"
share_b64=$(printf '%s' 'photos' | base64 | tr -d '\r\n')
resolve_out=$(HOME="$tmp/home" MODE=resolve JOB_ID=00000000000000000000000000000015 SHARE_B64="$share_b64" IMGZIP_SMB_CONF="$smb_conf" bash "$worker")
expected_path64=$(printf '%s' '/vol1/photo' | base64 | tr -d '\r\n')
echo "$resolve_out" | grep -q "\"path64\":\"$expected_path64\"" || { echo "FAIL resolve failed: $resolve_out" >&2; exit 1; }
echo 'PASS nas-worker resolve handles CRLF and compact path='

# 验证多并发下大小写不同子目录（Sub/a.jpg 与 sub/b.jpg）全部成功产出
mixed_case="$tmp/mixed-case"
mkdir -p "$mixed_case/Sub" "$mixed_case/sub"
printf 'a' > "$mixed_case/Sub/a.jpg"
printf 'b' > "$mixed_case/sub/b.jpg"
mixed_b64=$(printf '%s' "$mixed_case" | base64 | tr -d '\r\n')
mixed_job="$tmp/home/.cache/imgzip/jobs/00000000000000000000000000000016"
mkdir -p "$mixed_job"
HOME="$tmp/home" MODE=execute JOB_ID=00000000000000000000000000000016 SOURCES_B64="$mixed_b64" FORMAT=keep QUALITY=90 \
  RESIZE=none PIXELS=0 MAX_SIZE=0 THREADS=2 LOSSLESS=false NO_UPSCALE=true RECURSE=true \
  COPY_SKIPPED=false DRY_RUN=false bash "$worker" >"$mixed_job/out.events" 2>"$mixed_job/err.log"
grep -q '"state":"succeeded"' "$mixed_job/out.events" || { echo "FAIL mixed-case run failed" >&2; cat "$mixed_job/out.events" >&2; exit 1; }
[ "$(find "${mixed_case}_compressed" -type f | wc -l)" -eq 2 ] || { echo 'FAIL mixed-case output count != 2' >&2; exit 1; }
echo 'PASS nas-worker parallel mixed-case subdirectories'

# 验证 copy_file 落盘遇到同名目标冲突时自动编号不覆盖，以及 cleanup_old_jobs 只清理超出最近 20 个且带 done 的目录
func_dump="$tmp/funcs.sh"
awk '
  /^(encode|case_match|resolve_output_dir|copy_file|cleanup_old_jobs|event)\(\) \{/ { f=1 }
  f { print }
  f && /^\}$/ { f=0 }
' "$worker" > "$func_dump"
JOB_ID=00000000000000000000000000000017 \
TMP_DIR="$tmp" \
FUNC_DUMP="$func_dump" \
bash -c '
  set -euo pipefail
  source "$FUNC_DUMP"
  output="$TMP_DIR/copy-collision-out"
  job_root="$TMP_DIR/cleanup-jobs"
  job_dir="$job_root/current"
  mkdir -p "$output" "$job_dir"
  printf "old" > "$output/note.txt"
  printf "new" > "$TMP_DIR/src-note.txt"
  total=0 completed=0 succeeded=0 failed=0 skipped=0 before=0 after=0
  copy_total=1 copy_completed=0 copied=0 copy_failed=0 copied_bytes=0 dry=false
  copy_files=("$TMP_DIR/src-note.txt")
  planned_copies=("./note.txt")
  copy_file 0 >/dev/null
  [ -f "$output/note.txt" ] && [ -f "$output/note_2.txt" ] || { echo "FAIL copy_file did not auto-number collision" >&2; exit 1; }
  [ "$(cat "$output/note.txt")" = "old" ] && [ "$(cat "$output/note_2.txt")" = "new" ] || { echo "FAIL copy_file overwrote existing file" >&2; exit 1; }
  # 验证 cleanup_old_jobs 只删超出最近 20 个且带 done 的目录，保留未决目录
  for i in $(seq -w 1 22); do
    d="$job_root/done-$i"
    mkdir -p "$d"
    : > "$d/done"
    touch -d "2020-01-01 00:00:$i" "$d"
  done
  mkdir -p "$job_root/active-no-done"
  cleanup_old_jobs
  [ -d "$job_root/active-no-done" ] || { echo "FAIL cleanup_old_jobs removed active job without done" >&2; exit 1; }
  [ -d "$job_dir" ] || { echo "FAIL cleanup_old_jobs removed current job" >&2; exit 1; }
  remaining_done=$(find "$job_root" -maxdepth 2 -name done | wc -l)
  [ "$remaining_done" -eq 20 ] || { echo "FAIL cleanup_old_jobs kept $remaining_done done jobs instead of 20" >&2; exit 1; }
'
echo 'PASS nas-worker copy collision numbering and cleanup_old_jobs'

# 验证自动跳过动图（GIF / Animated WebP / APNG），静态图正常压缩，开启复制时动图原样保留
make_anim_folder() {
  local dir=$1
  mkdir -p "$dir"
  printf 'GIF89a0123456789012345' > "$dir/anim.gif"
  printf 'RIFF\x16\x00\x00\x00WEBPVP8X\x0a\x00\x00\x00\x02\x00\x00\x00\x00\x00\x00\x00\x00\x00' > "$dir/anim.webp"
  printf 'RIFF\x16\x00\x00\x00WEBPVP8X\x0a\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00' > "$dir/static.webp"
  printf '\x89PNG\r\n\x1a\n\x00\x00\x00\x0dIHDR\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x08acTL\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x04IDAT\x01\x02\x03\x04\x00\x00\x00\x00\x00\x00\x00\x00IEND\x00\x00\x00\x00' > "$dir/anim.png"
  printf '\x89PNG\r\n\x1a\n\x00\x00\x00\x0dIHDR\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x04IDAT\x01\x02\x03\x04\x00\x00\x00\x00\x00\x00\x00\x00IEND\x00\x00\x00\x00' > "$dir/static.png"
}

anim_skip="$tmp/anim-skip"
make_anim_folder "$anim_skip"
run_worker "$anim_skip" false false false 00000000000000000000000000000018
grep -q '"total":2' "$tmp/home/.cache/imgzip/jobs/00000000000000000000000000000018/out.events" || { echo 'FAIL nas anim skip total!=2' >&2; cat "$tmp/home/.cache/imgzip/jobs/00000000000000000000000000000018/out.events" >&2; exit 1; }
grep -q '"skipped":3' "$tmp/home/.cache/imgzip/jobs/00000000000000000000000000000018/out.events" || { echo 'FAIL nas anim skip skipped!=3' >&2; exit 1; }
[ -f "${anim_skip}_compressed/static.webp" ] && [ -f "${anim_skip}_compressed/static.png" ] || { echo 'FAIL nas static images missing' >&2; exit 1; }
[ ! -e "${anim_skip}_compressed/anim.gif" ] && [ ! -e "${anim_skip}_compressed/anim.webp" ] && [ ! -e "${anim_skip}_compressed/anim.png" ] || { echo 'FAIL nas animated image was compressed' >&2; exit 1; }

anim_copy="$tmp/anim-copy"
make_anim_folder "$anim_copy"
run_worker "$anim_copy" false true false 00000000000000000000000000000019
grep -q '"copyTotal":3' "$tmp/home/.cache/imgzip/jobs/00000000000000000000000000000019/out.events" || { echo 'FAIL nas anim copy copyTotal!=3' >&2; cat "$tmp/home/.cache/imgzip/jobs/00000000000000000000000000000019/out.events" >&2; exit 1; }
for f in anim.gif anim.webp anim.png; do
  cmp -s "$anim_copy/$f" "${anim_copy}_compressed/$f" || { echo "FAIL nas animated image altered: $f" >&2; exit 1; }
done
echo 'PASS nas-worker animated image skip and copy'

# 验证按文件头魔数识别真实图片格式：假 .jpg 真 PNG 传 --format jpeg；假 .png 真 JPEG 省略 --format；伪装后缀动图跳过并原样复制
magic_dir="$tmp/magic-header"
mkdir -p "$magic_dir"
printf '\x89PNG\r\n\x1a\n\x00\x00\x00\x0dIHDR\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x04IDAT\x01\x02\x03\x04\x00\x00\x00\x00\x00\x00\x00\x00IEND\x00\x00\x00\x00' > "$magic_dir/fake-png.jpg"
printf '\xff\xd8\xff\xe0\x00\x10JFIF\x00\x01\x01\x00\x00\x01' > "$magic_dir/fake-jpeg.png"
printf 'GIF89a0123456789012345' > "$magic_dir/fake-gif.jpg"
printf '\x89PNG\r\n\x1a\n\x00\x00\x00\x0dIHDR\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x08acTL\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x00\x04IDAT\x01\x02\x03\x04\x00\x00\x00\x00\x00\x00\x00\x00IEND\x00\x00\x00\x00' > "$magic_dir/fake-apng.jpg"
printf 'RIFF\x16\x00\x00\x00WEBPVP8X\x0a\x00\x00\x00\x02\x00\x00\x00\x00\x00\x00\x00\x00\x00' > "$magic_dir/fake-animwebp.jpg"
magic_job="$tmp/home/.cache/imgzip/jobs/0000000000000000000000000000001a"
mkdir -p "$magic_job"
magic_b64=$(printf '%s' "$magic_dir" | base64 | tr -d '\r\n')
magic_log="$tmp/magic-args.log"
HOME="$tmp/home" IMGZIP_ARG_LOG="$magic_log" MODE=execute JOB_ID=0000000000000000000000000000001a SOURCES_B64="$magic_b64" FORMAT=jpeg QUALITY=90 \
  RESIZE=none PIXELS=0 MAX_SIZE=0 THREADS=1 LOSSLESS=false NO_UPSCALE=true RECURSE=false \
  COPY_SKIPPED=true DRY_RUN=false bash "$worker" >"$magic_job/out.events" 2>"$magic_job/err.log"
grep -q '"total":2' "$magic_job/out.events" && grep -q '"skipped":3' "$magic_job/out.events" && grep -q '"copyTotal":3' "$magic_job/out.events" && grep -q '"state":"succeeded"' "$magic_job/out.events" || { echo 'FAIL nas magic header counts' >&2; cat "$magic_job/out.events" >&2; exit 1; }
grep -qx 'fake-png.jpg|jpeg' "$magic_log" || { echo 'FAIL nas fake-png.jpg did not pass --format jpeg' >&2; cat "$magic_log" >&2; exit 1; }
grep -qx 'fake-jpeg.png|' "$magic_log" || { echo 'FAIL nas fake-jpeg.png passed --format unexpectedly' >&2; cat "$magic_log" >&2; exit 1; }
for f in fake-gif.jpg fake-apng.jpg fake-animwebp.jpg; do
  cmp -s "$magic_dir/$f" "${magic_dir}_compressed/$f" || { echo "FAIL nas disguised animated image not copied verbatim: $f" >&2; exit 1; }
done
echo 'PASS nas-worker magic header format detection and disguised animations'

# 验证 NAS 端 ffmpeg 探测隔离（nasFfmpegAvailable 与 nasAvailable 独立）及 remux-ts 执行、非 AAC 回退、大小写去重跳过与清理
fake_ffmpeg="$tmp/home/bin/fake-ffmpeg"
cat > "$fake_ffmpeg" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
if [ "${1:-}" = "-version" ]; then echo "ffmpeg nas fixture 8.1"; exit 0; fi
has_nostdin=false; has_copy=false; has_faststart=false; has_mp4=false; has_bsf=false
input=''; out=''
while [ "$#" -gt 0 ]; do
  case "$1" in
    -nostdin) has_nostdin=true; shift;;
    -c) [ "${2:-}" = copy ] && has_copy=true; shift 2;;
    -movflags) [ "${2:-}" = "+faststart" ] && has_faststart=true; shift 2;;
    -f) [ "${2:-}" = mp4 ] && has_mp4=true; shift 2;;
    -bsf:a) [ "${2:-}" = aac_adtstoasc ] && has_bsf=true; shift 2;;
    -i) input="$2"; shift 2;;
    -hide_banner|-y) shift;;
    -loglevel) shift 2;;
    *) out="$1"; shift;;
  esac
done
if [ "$has_nostdin" != true ] || [ "$has_copy" != true ] || [ "$has_faststart" != true ] || [ "$has_mp4" != true ]; then
  echo 'Missing required ffmpeg flags' >&2
  exit 20
fi
if [ ! -f "$input" ] || [ -z "$out" ]; then
  echo 'Missing input or output path' >&2
  exit 21
fi
base=$(basename -- "$input")
if [[ "$base" == nonaac* ]] && [ "$has_bsf" = true ]; then
  printf 'broken-bsf' > "$out"
  echo 'Error initializing bitstream filter aac_adtstoasc' >&2
  exit 1
fi
if [[ "$base" == fail* ]]; then
  printf 'corrupt-half' > "$out"
  echo 'Corrupt ts packet fixture' >&2
  exit 1
fi
if [ "$has_bsf" = true ]; then printf 'nas-mp4-bsf' > "$out"; else printf 'nas-mp4-nobsf' > "$out"; fi
EOF
chmod +x "$fake_ffmpeg"

probe_ff_ok=$(PATH="$tmp/home/bin:$PATH" HOME="$tmp/home" IMGZIP_FFMPEG="$fake_ffmpeg" MODE=probe JOB_ID=00000000000000000000000000000020 bash "$worker")
echo "$probe_ff_ok" | grep -q '"nasAvailable":true' && echo "$probe_ff_ok" | grep -q '"nasFfmpegAvailable":true' || { echo "FAIL nas probe with ffmpeg: $probe_ff_ok" >&2; exit 1; }
probe_ff_miss=$(PATH="$tmp/home/bin:$PATH" HOME="$tmp/home" IMGZIP_FFMPEG="$tmp/no-such-ffmpeg" MODE=probe JOB_ID=00000000000000000000000000000021 bash "$worker")
echo "$probe_ff_miss" | grep -q '"nasAvailable":true' && echo "$probe_ff_miss" | grep -q '"nasFfmpegAvailable":false' || { echo "FAIL nas probe without ffmpeg: $probe_ff_miss" >&2; exit 1; }
echo 'PASS nas-worker isolated ffmpeg probe'

run_remux() {
  local source=$1 recurse=$2 dry=$3 id=$4 ff=$5
  local job="$tmp/home/.cache/imgzip/jobs/$id"
  mkdir -p "$job"
  local source_b64
  source_b64=$(printf '%s' "$source" | base64 | tr -d '\r\n')
  HOME="$tmp/home" IMGZIP_FFMPEG="$ff" MODE=execute JOB_ID="$id" SOURCES_B64="$source_b64" TASK_KIND=remux-ts \
    FORMAT=keep QUALITY=90 RESIZE=none PIXELS=0 MAX_SIZE=0 THREADS=1 LOSSLESS=false NO_UPSCALE=true \
    RECURSE="$recurse" COPY_SKIPPED=false DRY_RUN="$dry" bash "$worker" >"$job/out.events" 2>"$job/err.log"
}

remux_dir="$tmp/nas-remux"
mkdir -p "$remux_dir/sub"
printf 'ts1' > "$remux_dir/ok.ts"
printf 'ts2' > "$remux_dir/exist.ts"
printf 'keep-existing' > "$remux_dir/Exist.MP4"
printf 'ts3' > "$remux_dir/nonaac.ts"
printf 'ts4' > "$remux_dir/fail.ts"
printf 'ts5' > "$remux_dir/sub/nested.ts"
run_remux "$remux_dir" false false 00000000000000000000000000000022 "$fake_ffmpeg"
ev_file="$tmp/home/.cache/imgzip/jobs/00000000000000000000000000000022/out.events"
grep -q '"state":"partial"' "$ev_file" && grep -q '"total":3' "$ev_file" && grep -q '"succeeded":2' "$ev_file" && grep -q '"failed":1' "$ev_file" && grep -q '"skipped":1' "$ev_file" || { echo "FAIL nas remux counts" >&2; cat "$ev_file" >&2; exit 1; }
[ "$(cat "$remux_dir/ok.mp4")" = 'nas-mp4-bsf' ] || { echo 'FAIL nas ok.mp4 content' >&2; exit 1; }
[ "$(cat "$remux_dir/nonaac.mp4")" = 'nas-mp4-nobsf' ] || { echo 'FAIL nas nonaac.mp4 fallback' >&2; exit 1; }
[ "$(cat "$remux_dir/Exist.MP4")" = 'keep-existing' ] || { echo 'FAIL nas existing MP4 overwritten' >&2; exit 1; }
[ ! -e "$remux_dir/fail.mp4" ] && [ ! -e "$remux_dir/sub/nested.mp4" ] || { echo 'FAIL nas fail.mp4 or non-recursive nested.mp4 created' >&2; exit 1; }
[ -z "$(find "$remux_dir" -name '.imgzip-*.tmp.mp4')" ] || { echo 'FAIL nas leaked .tmp.mp4' >&2; exit 1; }

# 递归 + 缺 ffmpeg + dryRun 检查
run_remux "$remux_dir" true true 00000000000000000000000000000023 "$tmp/no-such-ffmpeg"
grep -q '"state":"dryRun"' "$tmp/home/.cache/imgzip/jobs/00000000000000000000000000000023/out.events" || { echo 'FAIL nas remux dryRun' >&2; exit 1; }
[ ! -e "$remux_dir/sub/nested.mp4" ] || { echo 'FAIL nas remux dryRun wrote mp4' >&2; exit 1; }

run_remux "$remux_dir" true false 00000000000000000000000000000024 "$tmp/no-such-ffmpeg"
grep -q '"state":"failed"' "$tmp/home/.cache/imgzip/jobs/00000000000000000000000000000024/out.events" || { echo 'FAIL nas remux missing ffmpeg did not fail' >&2; exit 1; }

run_remux "$remux_dir" true false 00000000000000000000000000000025 "$fake_ffmpeg"
[ "$(cat "$remux_dir/sub/nested.mp4")" = 'nas-mp4-bsf' ] || { echo 'FAIL nas recursive remux missed nested.ts' >&2; exit 1; }

all_skip="$tmp/nas-remux-skip"
mkdir -p "$all_skip"
printf 'ts' > "$all_skip/done.ts"
printf 'mp4' > "$all_skip/done.mp4"
run_remux "$all_skip" false false 00000000000000000000000000000026 "$fake_ffmpeg"
grep -q '"state":"succeeded"' "$tmp/home/.cache/imgzip/jobs/00000000000000000000000000000026/out.events" || { echo 'FAIL nas remux all-skipped' >&2; exit 1; }
echo 'PASS nas-worker remux-ts execution, fallback, skip, dryRun, and cleanup'
