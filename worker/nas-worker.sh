#!/usr/bin/env bash
# Received via SSH stdin. Dynamic values are base64-encoded in the request prelude.
# No jq/Python dependency. Requires Bash 4+, GNU find/stat/coreutils, util-linux setsid.
set -uo pipefail
umask 077
encode() { printf '%s' "$1" | base64 | tr -d '\r\n'; }
decode() { printf '%s' "$1" | base64 -d; }
job_root="$HOME/.cache/imgzip/jobs"
job_dir="$job_root/$JOB_ID"
engine="$HOME/bin/caesiumclt"
total=0 completed=0 succeeded=0 failed=0 skipped=0 before=0 after=0
copy_total=0 copy_completed=0 copied=0 copy_failed=0 copied_bytes=0
output='' stage='' dry=false
: "${COPY_SKIPPED:=false}"
: "${TASK_KIND:=image}"
: "${FFMPEG_PATH:=}"
resolve_ffmpeg() {
  local explicit="${IMGZIP_FFMPEG:-$FFMPEG_PATH}" candidate
  if [ -n "$explicit" ]; then
    if [ -x "$explicit" ]; then printf '%s' "$explicit"; return 0; fi
    command -v "$explicit" 2>/dev/null && return 0
    return 1
  fi
  candidate=$(command -v ffmpeg 2>/dev/null || true)
  if [ -n "$candidate" ] && [ -x "$candidate" ]; then printf '%s' "$candidate"; return 0; fi
  for candidate in /usr/trim/bin/ffmpeg /usr/local/bin/ffmpeg "$HOME/bin/ffmpeg"; do
    if [ -x "$candidate" ]; then printf '%s' "$candidate"; return 0; fi
  done
  return 1
}
event() {
  local kind="$1" state="$2" path="${3:-}" message="${4:-}" index="${5:--1}" size_before="${6:-$before}" size_after="${7:-$after}"
  printf '{"version":1,"jobId":"%s","type":"%s","state":"%s","total":%s,"completed":%s,"succeeded":%s,"failed":%s,"skipped":%s,"copyTotal":%s,"copyCompleted":%s,"copied":%s,"copyFailed":%s,"copiedBytes":%s,"beforeBytes":%s,"afterBytes":%s,"index":%s,"dryRun":%s,"path64":"%s","output64":"%s","message64":"%s"}\n' \
    "$JOB_ID" "$kind" "$state" "$total" "$completed" "$succeeded" "$failed" "$skipped" "$copy_total" "$copy_completed" "$copied" "$copy_failed" "$copied_bytes" "$size_before" "$size_after" "$index" "$dry" "$(encode "$path")" "$(encode "$output")" "$(encode "$message")"
}
terminal() {
  # stdout is the journal during execution; finish is visible only after its event is durable.
  event finished "$1" '' "${2:-}"
  if [ "$MODE" = execute ]; then : > "$job_dir/done"; fi
}
cleanup_stage() {
  if [ -n "$stage" ] && [[ "$stage" == "$output"/.imgzip-* ]]; then rm -rf -- "$stage"; fi
}
cleanup_all_stages() {
  # 并发池中每个子 shell 的 $stage 彼此独立；取消时必须按 jobId 通配清理全部半成品目录与 TS 临时文件。
  local tmp_file
  if [ -n "$output" ] && [ -d "$output" ]; then
    rm -rf -- "$output"/.imgzip-"$JOB_ID"-* 2>/dev/null || true
  fi
  if [ -f "$job_dir/temps" ]; then
    while IFS= read -r tmp_file; do
      [ -n "$tmp_file" ] || continue
      rm -f -- "$tmp_file" 2>/dev/null || true
    done < "$job_dir/temps"
  fi
}
cleanup_old_jobs() {
  # 只清理已确认完成（存在 done 标记）且超出最近 20 个的历史目录，绝不触碰运行中或未决目录。
  local keep=20 count=0 dir
  local done_dirs=()
  for dir in "$job_root"/*; do
    [ -d "$dir" ] || continue
    [ "$dir" != "$job_dir" ] || continue
    [ -f "$dir/done" ] || continue
    done_dirs+=("$dir")
  done
  [ "${#done_dirs[@]}" -gt "$keep" ] || return 0
  while IFS= read -r dir; do
    [ -n "$dir" ] || continue
    count=$((count + 1))
    if [ "$count" -gt "$keep" ]; then rm -rf -- "$dir" 2>/dev/null || true; fi
  done < <(ls -1dt -- "${done_dirs[@]}" 2>/dev/null || true)
}
pid_running() {
  local pid="$1" stat_line state
  if [ -r "/proc/$pid/stat" ]; then
    stat_line=$(cat "/proc/$pid/stat" 2>/dev/null || true)
    state=$(printf '%s' "$stat_line" | awk '{sub(/^.*\)[ ]*/,""); print $1}')
    if [ -z "$state" ] || [ "$state" = Z ] || [ "$state" = X ]; then return 1; fi
    return 0
  fi
  kill -0 "$pid" 2>/dev/null
}
group_has_children() {
  local list pid group state
  list=$(ps -eo pid=,pgid=,stat=) || return 0
  while read -r pid group state; do
    # 跳过僵尸进程（Z*），避免已退出的子进程阻塞取消确认。
    if [[ "${state:-}" == Z* ]]; then continue; fi
    if [ "$group" = "$$" ] && [ "$pid" != "$$" ] && pid_running "$pid"; then return 0; fi
  done <<< "$list"
  return 1
}
cancelled() {
  trap '' TERM INT
  # A child may ignore TERM. Do not acknowledge until the task group has drained.
  for attempt in 1 2 3 4 5 6 7 8 9 10; do
    if ! group_has_children; then cleanup_all_stages; terminal cancelled 'NAS task cancellation confirmed'; exit 0; fi
    sleep 0.5
  done
  printf '%s\n' 'Task descendants have not confirmed termination' >&2
  exit 0
}
unknown() { terminal unknown "$1"; exit 0; }
case_match() {
  local parent leaf entry lower
  parent=$(dirname -- "$1"); leaf=$(basename -- "$1" | tr '[:upper:]' '[:lower:]')
  [ -d "$parent" ] || return 1
  while IFS= read -r -d '' entry; do
    lower=$(basename -- "$entry" | tr '[:upper:]' '[:lower:]')
    if [ "$lower" = "$leaf" ]; then printf '%s' "$entry"; return 0; fi
  done < <(find "$parent" -mindepth 1 -maxdepth 1 -print0)
  return 1
}

case "$MODE" in
  probe)
    utils_ok=true
    for utility in bash find stat base64 setsid ps awk; do command -v "$utility" >/dev/null 2>&1 || utils_ok=false; done
    [ "${BASH_VERSINFO[0]}" -ge 4 ] || utils_ok=false
    ok="$utils_ok"
    [ -x "$engine" ] || ok=false
    "$engine" --version >/dev/null 2>&1 || ok=false
    ff_ok=false
    if [ "$utils_ok" = true ]; then
      if ff_bin=$(resolve_ffmpeg) && "$ff_bin" -version >/dev/null 2>&1; then ff_ok=true; fi
    fi
    probe_cores=$(nproc 2>/dev/null || printf 1)
    [[ "$probe_cores" =~ ^[0-9]+$ ]] || probe_cores=1
    probe_mem_mb=$(awk '/^MemAvailable/{printf "%d", $2/1024}' /proc/meminfo 2>/dev/null || printf 0)
    [[ "$probe_mem_mb" =~ ^[0-9]+$ ]] || probe_mem_mb=0
    printf '{"version":1,"jobId":"%s","type":"probe","connected":true,"nasAvailable":%s,"nasFfmpegAvailable":%s,"nasCores":%s,"nasMemoryMb":%s,"message64":"%s"}\n' "$JOB_ID" "$ok" "$ff_ok" "$probe_cores" "$probe_mem_mb" "$(encode 'SSH connected; engine, ffmpeg, and required utilities checked')"
    exit 0;;
  resolve)
    share=$(decode "$SHARE_B64")
    smb_confs=()
    if [ -n "${IMGZIP_SMB_CONF:-}" ]; then
      smb_confs=("$IMGZIP_SMB_CONF")
    else
      smb_confs=(/etc/samba/users/*.share.conf /etc/samba/smb.conf /etc/samba/smb.custom.conf)
    fi
    share_path=$(awk -v sec="[$share]" '
      {
        sub(/\r$/, "")
        gsub(/^[ \t]+|[ \t]+$/, "")
      }
      tolower($0)==tolower(sec) { f=1; next }
      f && /^\[/ { f=0; next }
      f && tolower($0) ~ /^path[ \t]*=/ {
        sub(/^[^=]*=[ \t]*/, "")
        gsub(/[ \t]+$/, "")
        print
        exit
      }
    ' "${smb_confs[@]}" 2>/dev/null || true)
    if [ -z "$share_path" ]; then share_path=$(testparm -s --parameter-name=path --section-name="$share" 2>/dev/null | head -n 1 || true); fi
    if [ -z "$share_path" ] || [[ "$share_path" != /* ]]; then event error failed '' 'Cannot resolve Samba share path'; exit 0; fi
    event resolved ready "$share_path"; exit 0;;
  inspect)
    if [ ! -d "$job_dir" ]; then unknown 'Remote job record not found'; fi
    [ ! -f "$job_dir/events.jsonl" ] || cat "$job_dir/events.jsonl"
    if [ ! -f "$job_dir/done" ]; then unknown 'Remote job has not confirmed completion; check again'; fi
    exit 0;;
  cancel)
    for attempt in 1 2 3 4 5 6 7 8 9 10; do [ -d "$job_dir" ] && break; sleep 0.5; done
    if [ ! -d "$job_dir" ]; then unknown 'Remote job record not found; cannot confirm cancellation'; fi
    if [ -f "$job_dir/done" ]; then cat "$job_dir/events.jsonl"; exit 0; fi
    : > "$job_dir/cancel"
    if [ -f "$job_dir/process" ]; then
      read -r task_pid task_start < "$job_dir/process"
      current_start=$(awk '{print $22}' "/proc/$task_pid/stat" 2>/dev/null || true)
      session_id=$(ps -o sid= -p "$task_pid" 2>/dev/null | tr -d ' ')
      if [[ "$task_pid" =~ ^[0-9]+$ ]] && [ "$current_start" = "$task_start" ] && [ "$session_id" = "$task_pid" ]; then
        kill -TERM -- "-$task_pid" 2>/dev/null || true
      fi
    fi
    for attempt in 1 2 3 4 5 6 7 8 9 10; do
      if [ -f "$job_dir/done" ]; then cat "$job_dir/events.jsonl"; exit 0; fi
      sleep 0.5
    done
    unknown 'Cancellation requested but remote termination is not yet confirmed';;
  launch)
    command -v setsid >/dev/null 2>&1 || { terminal failed 'setsid is required for verifiable NAS cancellation'; exit 0; }
    mkdir -p -- "$job_root" || exit 1
    mkdir -- "$job_dir" || { terminal failed 'Task ID already exists'; exit 0; }
    cleanup_old_jobs
    for variable in JOB_ID SOURCES_B64 TASK_KIND FFMPEG_PATH FORMAT QUALITY RESIZE PIXELS MAX_SIZE THREADS LOSSLESS NO_UPSCALE RECURSE COPY_SKIPPED DRY_RUN; do declare -p "$variable" >> "$job_dir/request.sh"; done
    printf '%s' "$SCRIPT_B64" | base64 -d > "$job_dir/runner.sh" || exit 1
    : > "$job_dir/events.jsonl"
    # Each task has its own session/process group. The SSH connection is just a reader.
    setsid bash -c 'source "$1/request.sh"; MODE=execute; export MODE; source "$1/runner.sh"' imgzip "$job_dir" \
      </dev/null >>"$job_dir/events.jsonl" 2>"$job_dir/diagnostic.log" &
    next_line=1; startup_ticks=0
    while :; do
      count=$(wc -l < "$job_dir/events.jsonl")
      if [ "$count" -ge "$next_line" ]; then sed -n "${next_line},${count}p" "$job_dir/events.jsonl"; next_line=$((count + 1)); fi
      if [ -f "$job_dir/done" ]; then
        sed -n "${next_line},\$p" "$job_dir/events.jsonl"
        exit 0
      fi
      # Detect an early crash before a terminal event rather than hanging indefinitely.
      if [ -f "$job_dir/process" ]; then
        read -r task_pid task_start < "$job_dir/process"
        current_start=$(awk '{print $22}' "/proc/$task_pid/stat" 2>/dev/null || true)
        if [ "$current_start" != "$task_start" ] && [ ! -f "$job_dir/done" ]; then unknown 'Remote runner exited without a terminal event'; fi
      else
        startup_ticks=$((startup_ticks + 1))
        if [ "$startup_ticks" -ge 34 ]; then unknown 'Remote runner did not acknowledge startup'; fi
      fi
      sleep 0.3
    done;;
  execute) ;;
  *) event error failed '' 'Unknown remote operation'; exit 1;;
esac

trap cancelled TERM INT
printf '%s %s\n' "$$" "$(awk '{print $22}' /proc/$$/stat)" > "$job_dir/process"
[ "$DRY_RUN" != true ] || dry=true
event phase preparing '' 'Building NAS file manifest'
sources=()
while IFS= read -r line; do [ -z "$line" ] || sources+=("$(decode "$line")"); done <<< "$SOURCES_B64"
if [ "${#sources[@]}" -eq 0 ]; then terminal failed 'No input paths'; exit 0; fi
source_root="${sources[0]%/}"
if [ ! -d "$source_root" ]; then source_root=$(dirname -- "$source_root"); fi
if [ "${#sources[@]}" -gt 1 ]; then
  for source_path in "${sources[@]}"; do
    if [ ! -f "$source_path" ] || [ "$(dirname -- "$source_path")" != "$source_root" ]; then terminal failed 'Select files from one directory'; exit 0; fi
  done
fi
if [ "$TASK_KIND" = remux-ts ]; then
  if [ "$source_root" = / ]; then terminal failed 'Select a subfolder instead of the filesystem root'; exit 0; fi
  ts_files=()
  include_ts() {
    local file="$1" lower target
    if [ -L "$file" ]; then return; fi
    lower=$(printf '%s' "$file" | tr '[:upper:]' '[:lower:]')
    case "$lower" in
      *.ts)
        target="${file%.*}.mp4"
        if case_match "$target" >/dev/null; then
          skipped=$((skipped + 1))
        else
          ts_files+=("$file")
        fi;;
    esac
  }
  for source_path in "${sources[@]}"; do
    if [ -L "$source_path" ]; then continue; fi
    if [ -d "$source_path" ]; then
      depth=(); [ "$RECURSE" = true ] || depth=(-maxdepth 1)
      if ! find -P "$source_path" "${depth[@]}" \( -type f -o -type l \) -print0 > "$job_dir/scan"; then
        terminal failed 'Cannot enumerate source directory'; exit 0
      fi
      while IFS= read -r -d '' file; do include_ts "$file"; done < "$job_dir/scan"
    elif [ -f "$source_path" ]; then include_ts "$source_path"
    else terminal failed 'Source path does not exist'; exit 0; fi
  done
  total=${#ts_files[@]}
  output="$source_root"
  event manifest ready
  if [ -f "$job_dir/cancel" ]; then cancelled; fi
  if [ "$dry" = true ]; then terminal dryRun 'Manifest validated; no output created'; exit 0; fi
  if [ "$total" -eq 0 ] && [ "$skipped" -eq 0 ]; then terminal empty 'No TS videos found'; exit 0; fi
  if [ "$total" -eq 0 ]; then terminal succeeded '目标 MP4 均已存在，已全部跳过。'; exit 0; fi
  if ! ffmpeg_bin=$(resolve_ffmpeg) || ! "$ffmpeg_bin" -version >/dev/null 2>&1; then
    terminal failed 'NAS 未检测到可用的 ffmpeg，请先在 NAS 安装 ffmpeg 并加入 PATH'; exit 0
  fi
  run_ffmpeg_cmd() {
    local src="$1" tmp="$2" use_bsf="$3" log="$4" ff_pid rc
    local args=(-hide_banner -loglevel error -nostdin -y -i "$src" -c copy)
    if [ "$use_bsf" = true ]; then args+=(-bsf:a aac_adtstoasc); fi
    args+=(-movflags +faststart -f mp4 "$tmp")
    if command -v nice >/dev/null 2>&1; then
      nice -n 10 "$ffmpeg_bin" "${args[@]}" >"$log" 2>&1 &
    else
      "$ffmpeg_bin" "${args[@]}" >"$log" 2>&1 &
    fi
    ff_pid=$!
    wait "$ff_pid"
    rc=$?
    return "$rc"
  }
  for index in "${!ts_files[@]}"; do
    [ ! -f "$job_dir/cancel" ] || cancelled
    file="${ts_files[$index]}"
    target="${file%.*}.mp4"
    if case_match "$target" >/dev/null; then
      skipped=$((skipped + 1)); completed=$((completed + 1))
      event file skipped "$file" '' "$index" 0 0
      continue
    fi
    tmp="$(dirname -- "$file")/.imgzip-$JOB_ID-$index.tmp.mp4"
    log="$job_dir/file-$index.log"
    printf '%s\n' "$tmp" >> "$job_dir/temps"
    rm -f -- "$tmp"
    size_before=$(stat -c%s -- "$file" 2>/dev/null || printf 0)
    run_ffmpeg_cmd "$file" "$tmp" true "$log"
    rc=$?
    [ ! -f "$job_dir/cancel" ] || cancelled
    if [ "$rc" -ne 0 ] && grep -Eiq 'aac_adtstoasc|bitstream filter|Error initializing output stream|Invalid data found|Could not find tag|bsf' "$log" 2>/dev/null; then
      rm -f -- "$tmp"
      run_ffmpeg_cmd "$file" "$tmp" false "$log"
      rc=$?
      [ ! -f "$job_dir/cancel" ] || cancelled
    fi
    if [ "$rc" -eq 0 ] && [ -s "$tmp" ]; then
      if case_match "$target" >/dev/null; then
        rm -f -- "$tmp"
        skipped=$((skipped + 1)); completed=$((completed + 1))
        event file skipped "$file" '' "$index" 0 0
      elif ln -- "$tmp" "$target" 2>/dev/null; then
        rm -f -- "$tmp"
        size_after=$(stat -c%s -- "$target" 2>/dev/null || printf 0)
        succeeded=$((succeeded + 1)); before=$((before + size_before)); after=$((after + size_after)); completed=$((completed + 1))
        event file succeeded "$file" '' "$index" "$size_before" "$size_after"
      elif mv -n -- "$tmp" "$target" 2>/dev/null && [ -s "$target" ] && [ ! -e "$tmp" ]; then
        size_after=$(stat -c%s -- "$target" 2>/dev/null || printf 0)
        succeeded=$((succeeded + 1)); before=$((before + size_before)); after=$((after + size_after)); completed=$((completed + 1))
        event file succeeded "$file" '' "$index" "$size_before" "$size_after"
      else
        rm -f -- "$tmp"
        failed=$((failed + 1)); completed=$((completed + 1))
        event file failed "$file" 'Cannot safely publish MP4 output' "$index" "$size_before" 0
      fi
    else
      rm -f -- "$tmp"
      err_text=$(tail -c 800 "$log" 2>/dev/null | tr '\n' ' ')
      failed=$((failed + 1)); completed=$((completed + 1))
      event file failed "$file" "ffmpeg exit=$rc; $err_text" "$index" "$size_before" 0
    fi
  done
  if [ "$failed" -eq 0 ]; then terminal succeeded
  elif [ "$succeeded" -gt 0 ]; then terminal partial
  else terminal failed; fi
  exit 0
fi
if [ ! -x "$engine" ] && [ "$dry" != true ]; then terminal failed 'caesiumclt is missing; run the existing -Setup command'; exit 0; fi
files=()
file_formats=()
copy_files=()
detect_real_format() {
  local file="$1" detected fallback
  fallback=$(printf '%s' "${file##*.}" | tr '[:upper:]' '[:lower:]')
  [ "$fallback" != jpg ] || fallback=jpeg
  if command -v od >/dev/null 2>&1; then
    detected=$(od -An -tx1 -N 12 -v -- "$file" 2>/dev/null | awk '
      { for (i=1; i<=NF; i++) b[++n] = tolower($i) }
      END {
        if (n >= 3 && b[1] b[2] b[3] == "ffd8ff") { print "jpeg"; exit }
        if (n >= 4 && b[1] b[2] b[3] b[4] == "89504e47") { print "png"; exit }
        if (n >= 12 && b[1] b[2] b[3] b[4] == "52494646" && b[9] b[10] b[11] b[12] == "57454250") { print "webp"; exit }
        if (n >= 6 && (b[1] b[2] b[3] b[4] b[5] b[6] == "474946383761" || b[1] b[2] b[3] b[4] b[5] b[6] == "474946383961")) { print "gif"; exit }
      }
    ' || true)
  fi
  if [ -n "$detected" ]; then printf '%s' "$detected"; else printf '%s' "$fallback"; fi
}
is_animated_webp() {
  local file="$1"
  command -v od >/dev/null 2>&1 || return 1
  od -An -tx1 -N 21 -v -- "$file" 2>/dev/null | awk '
    { for (i=1; i<=NF; i++) b[++n] = tolower($i) }
    END {
      if (n < 21) exit 1
      if (b[1] b[2] b[3] b[4] != "52494646") exit 1
      if (b[9] b[10] b[11] b[12] != "57454250") exit 1
      if (b[13] b[14] b[15] b[16] != "56503858") exit 1
      if (b[21] ~ /^[0-9a-f][2367abef]$/) exit 0
      exit 1
    }
  '
}
is_animated_png() {
  local file="$1" out rc offset chunks header_info len_type kind len
  command -v od >/dev/null 2>&1 || return 1
  out=$(od -An -tx1 -N 65536 -v -- "$file" 2>/dev/null | awk '
    function hd(c) { return index("0123456789abcdef", tolower(c)) - 1 }
    function hb(s) { return hd(substr(s, 1, 1)) * 16 + hd(substr(s, 2, 1)) }
    { for (i=1; i<=NF; i++) b[++n] = tolower($i) }
    END {
      if (n < 8) exit 1
      if (b[1] b[2] b[3] b[4] b[5] b[6] b[7] b[8] != "89504e470d0a1a0a") exit 1
      pos = 8; chunks = 0
      while (chunks < 256) {
        if (pos + 8 > n) {
          if (n == 65536) { printf "%d %d\n", pos, chunks; exit 2 }
          exit 1
        }
        len = (((hb(b[pos+1]) * 256 + hb(b[pos+2])) * 256 + hb(b[pos+3])) * 256 + hb(b[pos+4]))
        t = b[pos+5] b[pos+6] b[pos+7] b[pos+8]
        if (t == "6163544c") exit 0
        if (t == "49444154" || t == "49454e44") exit 1
        pos = pos + 12 + len
        chunks++
      }
      exit 1
    }
  ')
  rc=$?
  if [ "$rc" -eq 0 ]; then return 0; fi
  if [ "$rc" -ne 2 ]; then return 1; fi
  read -r offset chunks <<< "$out"
  while [ "$chunks" -lt 256 ]; do
    header_info=$(dd if="$file" bs=1 skip="$offset" count=8 2>/dev/null | od -An -tx1 -v 2>/dev/null | awk '
      function hd(c) { return index("0123456789abcdef", tolower(c)) - 1 }
      function hb(s) { return hd(substr(s, 1, 1)) * 16 + hd(substr(s, 2, 1)) }
      { for (i=1; i<=NF; i++) b[++n] = tolower($i) }
      END {
        if (n < 8) exit 1
        len = (((hb(b[1]) * 256 + hb(b[2])) * 256 + hb(b[3])) * 256 + hb(b[4]))
        t = b[5] b[6] b[7] b[8]
        printf "%s %d\n", t, len
      }
    ') || return 1
    read -r kind len <<< "$header_info"
    if [ "$kind" = "6163544c" ]; then return 0; fi
    if [ "$kind" = "49444154" ] || [ "$kind" = "49454e44" ]; then return 1; fi
    offset=$((offset + 12 + len))
    chunks=$((chunks + 1))
  done
  return 1
}
include_file() {
  local file="$1" lower real_fmt
  lower=$(printf '%s' "$file" | tr '[:upper:]' '[:lower:]')
  if [ -L "$file" ]; then skipped=$((skipped + 1)); return; fi
  case "$lower" in
    *.jpg|*.jpeg|*.png|*.webp)
      real_fmt=$(detect_real_format "$file")
      if [ "$real_fmt" = gif ]; then
        skipped=$((skipped + 1)); [ "$COPY_SKIPPED" != true ] || copy_files+=("$file")
      elif [ "$real_fmt" = png ] && is_animated_png "$file"; then
        skipped=$((skipped + 1)); [ "$COPY_SKIPPED" != true ] || copy_files+=("$file")
      elif [ "$real_fmt" = webp ] && is_animated_webp "$file"; then
        skipped=$((skipped + 1)); [ "$COPY_SKIPPED" != true ] || copy_files+=("$file")
      else
        files+=("$file")
        file_formats+=("$real_fmt")
      fi;;
    *) skipped=$((skipped + 1)); [ "$COPY_SKIPPED" != true ] || copy_files+=("$file");;
  esac
}
if [ "$COPY_SKIPPED" = true ] && { [ "${#sources[@]}" -ne 1 ] || [ ! -d "${sources[0]}" ]; }; then
  COPY_SKIPPED=false
fi
for source_path in "${sources[@]}"; do
  if [ -L "$source_path" ]; then skipped=$((skipped + 1)); continue; fi
  if [ -d "$source_path" ]; then
    depth=(); [ "$RECURSE" = true ] || depth=(-maxdepth 1)
    # Use a materialized NUL-delimited manifest so enumeration failure cannot look like success.
    if ! find -P "$source_path" "${depth[@]}" \( -type f -o -type l \) -print0 > "$job_dir/scan"; then
      terminal failed 'Cannot enumerate source directory'; exit 0
    fi
    while IFS= read -r -d '' file; do include_file "$file"; done < "$job_dir/scan"
  elif [ -f "$source_path" ]; then include_file "$source_path"
  else terminal failed 'Source path does not exist'; exit 0; fi
done
total=${#files[@]}
copy_total=${#copy_files[@]}
planned=()
declare -A used_names=()
for file in "${files[@]}"; do
  relative="${file#"$source_root"/}"; directory=$(dirname -- "$relative")
  leaf=$(basename -- "$relative"); stem="${leaf%.*}"; extension=$(printf '%s' "${leaf##*.}" | tr '[:upper:]' '[:lower:]')
  if [ "$FORMAT" != keep ]; then extension="$FORMAT"; [ "$extension" != jpeg ] || extension=jpg; fi
  leaf="$stem.$extension"; serial=2
  while :; do
    candidate="$directory/$leaf"; key=$(printf '%s' "$candidate" | tr '[:upper:]' '[:lower:]')
    [ -n "${used_names[$key]:-}" ] || break
    leaf="${stem}_$serial.$extension"; serial=$((serial + 1))
  done
  used_names[$key]=1; planned+=("$candidate")
done
planned_copies=()
for file in "${copy_files[@]}"; do
  relative="${file#"$source_root"/}"; directory=$(dirname -- "$relative")
  leaf=$(basename -- "$relative"); stem="${leaf%.*}"; extension=''
  [ "$leaf" = "$stem" ] || extension=".${leaf##*.}"
  candidate="$directory/$leaf"; serial=2
  while :; do
    key=$(printf '%s' "$candidate" | tr '[:upper:]' '[:lower:]')
    [ -n "${used_names[$key]:-}" ] || break
    candidate="$directory/${stem}_$serial$extension"; serial=$((serial + 1))
  done
  used_names[$key]=1; planned_copies+=("$candidate")
done
output="${source_root%/}_compressed"
if [ "$source_root" = / ]; then terminal failed 'Select a subfolder instead of the filesystem root'; exit 0; fi
suffix=2
while case_match "$output" >/dev/null; do output="${source_root%/}_compressed_$suffix"; suffix=$((suffix + 1)); done
event manifest ready
if [ -f "$job_dir/cancel" ]; then cancelled; fi
if [ "$dry" = true ]; then terminal dryRun 'Manifest validated; no output created'; exit 0; fi
if [ "$total" -eq 0 ] && [ "$copy_total" -eq 0 ]; then terminal empty 'No supported images or files to copy'; exit 0; fi
while ! mkdir -- "$output" 2>/dev/null; do
  if [ ! -e "$output" ] && [ ! -L "$output" ]; then terminal failed 'Cannot create output directory'; exit 0; fi
  output="${source_root%/}_compressed_$suffix"; suffix=$((suffix + 1))
done
event manifest ready
resolve_output_dir() {
  local relative_dir="$1" destination="$output" remaining component matched
  if [ "$relative_dir" != . ] && [ -n "$relative_dir" ]; then
    remaining="$relative_dir"
    while [ -n "$remaining" ]; do
      component="${remaining%%/*}"
      if [ "$remaining" = "$component" ]; then remaining=''; else remaining="${remaining#*/}"; fi
      matched=$(case_match "$destination/$component" || true)
      if [ -n "$matched" ]; then destination="$matched"; else destination="$destination/$component"; fi
      if ! mkdir -p -- "$destination"; then return 1; fi
    done
  fi
  printf '%s' "$destination"
}
copy_file() {
  local index="$1"
  local file="${copy_files[$index]}" relative="${planned_copies[$index]}"
  local relative_dir destination leaf stem extension target temporary size serial
  relative_dir=$(dirname -- "$relative")
  if ! destination=$(resolve_output_dir "$relative_dir"); then
    copy_failed=$((copy_failed + 1)); copy_completed=$((copy_completed + 1))
    event copy failed "$file" 'Cannot create copy destination' "$index" 0 0; return
  fi
  leaf=$(basename -- "$relative")
  if [[ "$leaf" == *.* ]] && [[ "$leaf" != .* || "$leaf" == *.*.* ]]; then
    stem="${leaf%.*}"; extension=".${leaf##*.}"
  else
    stem="$leaf"; extension=''
  fi
  target="$destination/$leaf"; serial=2
  while case_match "$target" >/dev/null; do
    target="$destination/${stem}_$serial$extension"; serial=$((serial + 1))
  done
  temporary="$destination/.imgzip-copy-$JOB_ID-$index.tmp"
  rm -f -- "$temporary"
  size=$(stat -c%s -- "$file" 2>/dev/null || printf 0)
  if cp -p -- "$file" "$temporary" && ln -- "$temporary" "$target"; then
    rm -f -- "$temporary"
    copied=$((copied + 1)); copy_completed=$((copy_completed + 1)); copied_bytes=$((copied_bytes + size))
    event copy copied "$file" '' "$index" 0 0
  else
    rm -f -- "$temporary"
    copy_failed=$((copy_failed + 1)); copy_completed=$((copy_completed + 1))
    event copy failed "$file" 'Cannot copy file safely' "$index" 0 0
  fi
}
copy_all() {
  local index
  for index in "${!copy_files[@]}"; do
    [ ! -f "$job_dir/cancel" ] || cancelled
    copy_file "$index"
  done
}
if [ "$total" -eq 0 ]; then
  copy_all
  if [ "$copy_failed" -eq 0 ]; then terminal succeeded; else terminal failed; fi
  exit 0
fi
# 并行池：caesiumclt 的 --threads 是作业级并行，单文件调用时多线程无效，
# 这里并发跑多个单文件作业以吃满多核（4 核实测约 3.2 倍）。
# 安全上限：客户端请求值、NAS 实际核数、硬上限三者取最小——客户端传什么都不得突破。
# （0.3.4 曾以 PC 的 32 核为请求值，单任务起了 32 个引擎进程，把 NAS 拖垮。）
requested_jobs="${THREADS:-2}"
[[ "$requested_jobs" =~ ^[0-9]+$ ]] || requested_jobs=2
[ "$requested_jobs" -ge 1 ] || requested_jobs=2
nas_cores=$(nproc 2>/dev/null || printf 1)
[[ "$nas_cores" =~ ^[0-9]+$ ]] || nas_cores=1
[ "$nas_cores" -ge 1 ] || nas_cores=1
hard_job_cap=4
max_jobs=$requested_jobs
[ "$max_jobs" -gt "$nas_cores" ] && max_jobs=$nas_cores
[ "$max_jobs" -gt "$hard_job_cap" ] && max_jobs=$hard_job_cap
[ "$max_jobs" -ge 1 ] || max_jobs=1
printf 'concurrency: requested=%s nas_cores=%s effective=%s cap=%s\n' "$requested_jobs" "$nas_cores" "$max_jobs" "$hard_job_cap" >> "$job_dir/diagnostic.log"
if [ "$max_jobs" -ne "$requested_jobs" ]; then
  event phase preparing '' "NAS 并发已限制为 $max_jobs（请求 $requested_jobs，NAS $nas_cores 核，硬上限 $hard_job_cap）"
fi

# 内存守卫：可用内存越低允许的并发越少；读不到内存信息时保守取 2。
# IMGZIP_MEM_AVAILABLE_KB 仅用于平台条件测试，生产环境默认读取 /proc/meminfo。
mem_available_kb() {
  local avail_kb
  if [[ "${IMGZIP_MEM_AVAILABLE_KB:-}" =~ ^[0-9]+$ ]]; then
    avail_kb=$IMGZIP_MEM_AVAILABLE_KB
  else
    avail_kb=$(awk '/^MemAvailable/{print $2}' /proc/meminfo 2>/dev/null || printf 0)
  fi
  [[ "$avail_kb" =~ ^[0-9]+$ ]] || avail_kb=0
  printf '%s' "$avail_kb"
}

mem_guard_limit() {
  local avail_kb
  avail_kb=$(mem_available_kb)
  if [ "$avail_kb" -le 0 ]; then printf 2
  elif [ "$avail_kb" -lt 1500000 ]; then printf 1
  elif [ "$avail_kb" -lt 3000000 ]; then printf 2
  else printf 4
  fi
}
mem_warned=false

run_one() {
  local index="$1" file="${files[$1]}" stage="$output/.imgzip-$JOB_ID-$1" log="$job_dir/file-$1.log" result="$job_dir/result-$1"
  local args=(-e --keep-dates --threads 1)
  local real_fmt size_before size_after generated relative relative_dir destination directory_ok leaf target serial rc remaining component matched
  real_fmt="${file_formats[$1]:-}"
  if [ -z "$real_fmt" ]; then real_fmt=$(detect_real_format "$file"); fi
  if [ "$FORMAT" != keep ] && [ "$FORMAT" != "$real_fmt" ]; then args+=(--format "$FORMAT"); fi
  if [ "$LOSSLESS" = true ]; then args+=(--lossless); else args+=(-q "$QUALITY"); [ "$MAX_SIZE" -eq 0 ] || args+=(--max-size "$MAX_SIZE"); fi
  if [ "$RESIZE" != none ]; then
    case "$RESIZE" in long) option=--long-edge;; short) option=--short-edge;; width) option=--width;; height) option=--height;; esac
    args+=("$option" "$PIXELS"); [ "$NO_UPSCALE" != true ] || args+=(--no-upscale)
  fi
  size_before=$(stat -c%s -- "$file" 2>/dev/null || printf 0)
  if ! mkdir -- "$stage" 2>/dev/null; then printf 'failed|%s|0|Cannot create staging directory\n' "$size_before" > "$result"; return; fi
  # nice 让 NAS 在满载时仍能响应 SSH/SMB（不影响压缩结果）。
  if command -v nice >/dev/null 2>&1; then
    nice -n 10 "$engine" "${args[@]}" -o "$stage" "$file" > "$log" 2>&1
  else
    "$engine" "${args[@]}" -o "$stage" "$file" > "$log" 2>&1
  fi
  rc=$?
  generated=()
  while IFS= read -r -d '' item; do generated+=("$item"); done < <(find "$stage" -type f -print0)
  if [ "$rc" -ne 0 ] || [ "${#generated[@]}" -ne 1 ]; then
    printf 'failed|%s|0|caesium exit=%s; %s\n' "$size_before" "$rc" "$(tail -c 800 "$log" | tr '\n' ' ')" > "$result"; return
  fi
  relative="${planned[$index]}"; relative_dir=$(dirname -- "$relative")
  if ! destination=$(resolve_output_dir "$relative_dir"); then
    printf 'failed|%s|0|Cannot create target subdirectory\n' "$size_before" > "$result"; return
  fi
  leaf=$(basename -- "$relative"); target="$destination/$leaf"; serial=2
  while case_match "$target" >/dev/null; do target="$destination/${leaf%.*}_$serial.${leaf##*.}"; serial=$((serial + 1)); done
  size_after=$(stat -c%s -- "${generated[0]}" 2>/dev/null || printf 0)
  # Hard-link promotion is atomic and refuses an existing destination (same filesystem).
  if ln -- "${generated[0]}" "$target"; then printf 'succeeded|%s|%s|\n' "$size_before" "$size_after" > "$result"
  else printf 'failed|0|0|Cannot safely publish output\n' > "$result"; fi
}

# 在启动并发池前串行预建全部目标子目录，避免仅大小写不同的路径竞态建出两个目录。
for _rel in "${planned[@]}"; do
  resolve_output_dir "$(dirname -- "$_rel")" >/dev/null || true
done
declare -A job_of_pid=()
running=0; next=0
while [ "$next" -lt "$total" ] || [ "$running" -gt 0 ]; do
  [ ! -f "$job_dir/cancel" ] || cancelled
  while [ "$next" -lt "$total" ]; do
    mem_cap=$(mem_guard_limit)
    limit=$max_jobs
    [ "$mem_cap" -lt "$limit" ] && limit=$mem_cap
    [ "$limit" -ge 1 ] || limit=1
    [ "$running" -lt "$limit" ] || break
    if [ "$limit" -lt "$max_jobs" ] && [ "$mem_warned" = false ]; then
      mem_warned=true
      printf 'memory guard: effective=%s (max_jobs=%s)\n' "$limit" "$max_jobs" >> "$job_dir/diagnostic.log"
      event phase preparing '' "NAS 可用内存偏低，并发已降至 $limit"
    fi
    printf 'dispatch: next=%s running=%s limit=%s mem_available_kb=%s\n' "$next" "$running" "$limit" "$(mem_available_kb)" >> "$job_dir/diagnostic.log"
    run_one "$next" &
    job_of_pid[$!]="$next"
    running=$((running + 1)); next=$((next + 1))
  done
  sleep 0.05
  for pid in "${!job_of_pid[@]}"; do
    pid_running "$pid" && continue
    wait "$pid" 2>/dev/null || true
    index="${job_of_pid[$pid]}"; unset 'job_of_pid[$pid]'
    running=$((running - 1))
    result="$job_dir/result-$index"
    state='failed'; size_before=0; size_after=0; message='Task did not produce a result'
    if [ -f "$result" ]; then IFS='|' read -r state size_before size_after message < "$result"; fi
    file="${files[$index]}"
    if [ "$state" = succeeded ]; then
      succeeded=$((succeeded + 1)); before=$((before + size_before)); after=$((after + size_after)); message=''
    else
      failed=$((failed + 1)); size_after=0
    fi
    completed=$((completed + 1))
    event file "$state" "$file" "$message" "$index" "$size_before" "$size_after"
    stage="$output/.imgzip-$JOB_ID-$index"; cleanup_stage; stage=''
    rm -f -- "$result"
  done
done
copy_all
if [ "$failed" -eq 0 ] && [ "$copy_failed" -eq 0 ]; then terminal succeeded
elif [ "$succeeded" -gt 0 ] || [ "$copied" -gt 0 ]; then terminal partial
else terminal failed; fi
