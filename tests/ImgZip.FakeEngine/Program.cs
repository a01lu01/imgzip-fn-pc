using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

if (args.Contains("bash") && args.Contains("-s"))
{
    // A transport fixture: parse the actual safe prelude, never execute the received Bash.
    var script = await Console.In.ReadToEndAsync();
    var variables = Regex.Matches(script, "(?m)^([A-Z_0-9]+)=\\$\\(printf '%s' '([A-Za-z0-9+/=]*)' \\| base64 -d\\)$")
        .ToDictionary(m => m.Groups[1].Value, m => Encoding.UTF8.GetString(Convert.FromBase64String(m.Groups[2].Value)));
    var mode = variables["MODE"]; var id = variables["JOB_ID"];
    string Encode(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
    void Emit(object value) => Console.WriteLine(JsonSerializer.Serialize(value));
    if (mode == "probe")
    {
        if (args.Any(a => a.EndsWith("@authfail"))) { Console.Error.WriteLine("Permission denied (publickey)."); return 255; }
        if (args.Any(a => a.EndsWith("@offline"))) { Console.Error.WriteLine("ssh: connect to host nas port 22: Connection timed out"); return 255; }
        Emit(new
        {
            version = 1, jobId = id, type = "probe", connected = true,
            nasAvailable = !args.Any(a => a.EndsWith("@missing")),
            nasFfmpegAvailable = !args.Any(a => a.EndsWith("@missing-ffmpeg"))
        });
        return 0;
    }
    if (mode == "resolve") { Emit(new { version = 1, jobId = id, type = "resolved", path64 = Encode("/vol1/photo") }); return 0; }
    var taskKind = variables.TryGetValue("TASK_KIND", out var kind) ? kind : "image";
    var remoteOutput = taskKind == "remux-ts" ? "/vol1/photo/trip" : "/vol1/photo/trip_compressed";
    if (mode == "cancel") { Emit(new { version = 1, jobId = id, type = "finished", state = "unknown", message64 = Encode("Remote termination not confirmed") }); return 0; }
    if (mode == "launch")
    {
        Emit(new { version = 1, jobId = id, type = "manifest", state = "ready", total = 1, completed = 0, output64 = Encode(remoteOutput) });
        var path = Encoding.UTF8.GetString(Convert.FromBase64String(variables["SOURCES_B64"].Split('\n')[0]));
        if (path.Contains("disconnect")) { Console.Error.WriteLine("Transport lost"); return 255; }
        Emit(new { version = 1, jobId = id, type = "file", state = "succeeded", index = 0, total = 1, completed = 1, succeeded = 1, beforeBytes = 100, afterBytes = 50, path64 = Encode(path), output64 = Encode(remoteOutput) });
    }
    Emit(new { version = 1, jobId = id, type = "finished", state = "succeeded", total = 1, completed = 1, succeeded = 1, beforeBytes = 100, afterBytes = 50, output64 = Encode(remoteOutput) });
    return 0;
}

// Deterministic ffmpeg fixture for remux-ts execution-layer tests.
if (args.SequenceEqual(["-version"])) { Console.WriteLine("ffmpeg fixture 8.1"); return 0; }
if (args.Contains("-c") && args.Contains("copy") && args.Contains("-f") && args.Contains("mp4"))
{
    if (!args.Contains("-hide_banner") || !args.Contains("-nostdin") || !args.Contains("-movflags") || !args.Contains("+faststart"))
    {
        Console.Error.WriteLine("Missing required ffmpeg flags.");
        return 20;
    }
    var inputIndex = Array.IndexOf(args, "-i");
    if (inputIndex < 0 || inputIndex + 1 >= args.Length) { Console.Error.WriteLine("Missing -i input."); return 21; }
    var input = args[inputIndex + 1];
    var outputFile = args[^1];
    if (!File.Exists(input)) { Console.Error.WriteLine($"Missing input: {input}"); return 22; }
    var name = Path.GetFileName(input);
    var hasAacBsf = args.Contains("-bsf:a") && args.Contains("aac_adtstoasc");
    if (name.StartsWith("slow", StringComparison.OrdinalIgnoreCase))
    {
        await File.WriteAllTextAsync(outputFile, "partial-ts-remux");
        await Task.Delay(TimeSpan.FromSeconds(20));
    }
    if (name.StartsWith("nonaac", StringComparison.OrdinalIgnoreCase) && hasAacBsf)
    {
        await File.WriteAllTextAsync(outputFile, "broken-bsf");
        Console.Error.WriteLine("Error initializing bitstream filter aac_adtstoasc for non-AAC stream");
        return 1;
    }
    if (name.StartsWith("fail", StringComparison.OrdinalIgnoreCase))
    {
        await File.WriteAllTextAsync(outputFile, "corrupt-half");
        Console.Error.WriteLine($"Corrupt ts packet fixture: {input}");
        return 1;
    }
    var payload = hasAacBsf ? "mp4-with-aac-bsf" : "mp4-without-aac-bsf";
    await File.WriteAllTextAsync(outputFile, payload);
    return 0;
}

// A deterministic child process to test the real worker without image codecs or a NAS.
if (args.SequenceEqual(["--version"])) { Console.WriteLine("caesiumclt fixture"); return 0; }
if (args.Length < 3) return 10;
var outputIndex = Array.IndexOf(args, "-o");
if (outputIndex < 0) return 11;
var output = args[outputIndex + 1];
if (!args.Contains("-e") || !args.Contains("--keep-dates") || !args.Contains("--threads")) return 13;
if (args.Contains("--lossless") && (args.Contains("-q") || args.Contains("--max-size"))) return 14;
var formatIndex = Array.IndexOf(args, "--format");
var format = formatIndex >= 0 ? args[formatIndex + 1] : null;
var verboseIndex = Array.IndexOf(args, "--verbose");
var verbose = verboseIndex >= 0 && verboseIndex + 1 < args.Length && int.TryParse(args[verboseIndex + 1], out var parsedVerbose) ? parsedVerbose : 1;

// 组批调用：收集全部输入文件（跳过选项及其参数），逐个产出与真实引擎一致的输出。
var valueOptions = new HashSet<string>(StringComparer.Ordinal)
{
    "-o", "--threads", "-q", "--format", "--max-size", "--long-edge", "--short-edge", "--width", "--height", "--verbose",
    "--jpeg-chroma-subsampling", "--png-opt-level"
};
var inputs = new List<string>();
for (var i = 0; i < args.Length; i++)
{
    var argument = args[i];
    if (valueOptions.Contains(argument)) { i++; continue; }
    if (argument.StartsWith('-')) continue;
    inputs.Add(argument);
}
if (inputs.Count == 0) { Console.Error.WriteLine("Source argument was corrupted."); return 12; }

Directory.CreateDirectory(output);
var success = 0; var errors = 0;
foreach (var source in inputs)
{
    var name = Path.GetFileName(source);
    if (!File.Exists(source)) { Console.Error.WriteLine($"Missing source: {source}"); errors++; continue; }
    if (name.StartsWith("slow", StringComparison.Ordinal)) await Task.Delay(TimeSpan.FromSeconds(20));
    if (name.StartsWith("fail", StringComparison.Ordinal))
    {
        Console.Error.WriteLine($"Decoder failure fixture: {source}");
        if (verbose >= 3) Console.WriteLine($"[Error] {source} -> Decoder failure fixture");
        errors++; continue;
    }
    if (name.StartsWith("empty", StringComparison.Ordinal)) { Console.Error.WriteLine($"Empty output fixture: {source}"); errors++; continue; }
    var extension = Path.GetExtension(source).TrimStart('.').ToLowerInvariant();
    var bytes = await File.ReadAllBytesAsync(source);
    var realFormat = DetectRealFormat(bytes, extension);
    if (format is not null)
    {
        if (realFormat == format)
        {
            Console.Error.WriteLine($"Same-format conversion is invalid: {source}");
            if (verbose >= 3) Console.WriteLine($"[Error] {source} -> {Path.Combine(output, name)}");
            errors++; continue;
        }
        extension = format == "jpeg" ? "jpg" : format;
    }
    var target = Path.Combine(output, Path.GetFileNameWithoutExtension(source) + "." + extension);
    var outBytes = bytes[..Math.Max(1, bytes.Length / 2)];
    if (format == "jpeg" && outBytes.Length >= 3) { outBytes[0] = 0xFF; outBytes[1] = 0xD8; outBytes[2] = 0xFF; }
    else if (format == "png" && outBytes.Length >= 4) { outBytes[0] = 0x89; outBytes[1] = 0x50; outBytes[2] = 0x4E; outBytes[3] = 0x47; }
    await File.WriteAllBytesAsync(target, outBytes);
    success++;
    if (verbose >= 3) Console.WriteLine($"[Success] {source} -> {target}");
}
Console.WriteLine($"Compressed {inputs.Count} files ({success} success, 0 skipped, {errors} errors)");
return 0;

static string DetectRealFormat(byte[] bytes, string extension)
{
    if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "jpeg";
    if (bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return "png";
    if (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
        bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50) return "webp";
    if (bytes.Length >= 6 && bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38 &&
        (bytes[4] == 0x37 || bytes[4] == 0x39) && bytes[5] == 0x61) return "gif";
    return extension == "jpg" ? "jpeg" : extension;
}
