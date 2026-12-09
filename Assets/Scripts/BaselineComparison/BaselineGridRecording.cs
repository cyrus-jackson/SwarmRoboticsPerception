#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

/// <summary>Exports one pass of the source clips in the same order as the Game view.</summary>
internal static class BaselineGridRecording
{
    private static readonly Dictionary<string, Task<(string path, bool alreadyRecorded)>> Pending =
        new Dictionary<string, Task<(string path, bool alreadyRecorded)>>();

    internal static Task<(string path, bool alreadyRecorded)> Start(string[] clips, int frameRate, string output = null)
    {
        foreach (string clip in clips)
            if (!File.Exists(clip)) throw new FileNotFoundException($"Could not find '{clip}'.");

        output ??= OutputPath(clips, Path.Combine("Grid Recordings", "Baseline Comparison",
            new DirectoryInfo(Path.GetDirectoryName(clips[0])).Name));
        lock (Pending)
        {
            if (File.Exists(output)) return Task.FromResult((output, true));
            if (Pending.TryGetValue(output, out var existing)) return existing;

            string ffmpeg = MotionPresentationCapture.FindFfmpeg();
            var export = Task.Run(() =>
            {
                try { return Export(ffmpeg, clips, frameRate, Path.GetDirectoryName(output), output); }
                finally
                {
                    lock (Pending) Pending.Remove(output);
                }
            });
            Pending.Add(output, export);
            return export;
        }
    }

    internal static string OutputPath(string[] clips, string projectRelativeFolder, string fileStem = "grid")
    {
        string project = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        string projectPrefix = project + Path.DirectorySeparatorChar;
        string[] sourceIds = Array.ConvertAll(clips, clip =>
            clip.StartsWith(projectPrefix, StringComparison.Ordinal) ? clip.Substring(projectPrefix.Length) : clip);
        string digest;
        using (var sha = SHA256.Create())
            digest = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(string.Join("\0", sourceIds))), 0, 8)
                .Replace("-", "").ToLowerInvariant();

        return Path.Combine(project, projectRelativeFolder, $"{fileStem}_{digest}.mp4");
    }

    private static (string path, bool alreadyRecorded) Export(string ffmpeg, string[] clips, int frameRate,
        string folder, string output)
    {
        Directory.CreateDirectory(folder);
        string partial = Path.Combine(folder, $".grid_{Guid.NewGuid():N}.mp4");
        try
        {
            string fps = frameRate.ToString(CultureInfo.InvariantCulture);
            var arguments = new StringBuilder("-hide_banner -nostdin -loglevel error -n");
            var filter = new StringBuilder();
            for (int i = 0; i < clips.Length; i++)
            {
                arguments.Append(" -i ").Append(MotionPresentationCapture.Quote(clips[i]));
                filter.Append($"[{i}:v]setpts=PTS-STARTPTS,fps={fps},")
                    .Append("scale=640:360:force_original_aspect_ratio=decrease:force_divisible_by=2,")
                    .Append($"pad=640:360:(ow-iw)/2:(oh-ih)/2,setsar=1,format=yuv420p[v{i}];");
            }

            // xstack holds the last frame of each shorter clip until the longest clip ends.
            filter.Append("[v0][v1][v2][v3]xstack=inputs=4:layout=0_0|w0_0|0_h0|w0_h0:shortest=0[grid]");
            arguments.Append(" -filter_complex ").Append(MotionPresentationCapture.Quote(filter.ToString()))
                .Append(" -map ").Append(MotionPresentationCapture.Quote("[grid]"))
                .Append(" -an -c:v libx264 -preset fast -crf 17 -movflags +faststart ")
                .Append(MotionPresentationCapture.Quote(partial));

            using (var process = Process.Start(new ProcessStartInfo
            {
                FileName = ffmpeg,
                Arguments = arguments.ToString(),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            }))
            {
                string error = process.StandardError.ReadToEnd();
                process.WaitForExit();
                if (process.ExitCode != 0 || !File.Exists(partial) || new FileInfo(partial).Length == 0)
                    throw new IOException($"Could not export the comparison grid. {error.Trim()}");
            }

            try { File.Move(partial, output); }
            catch (IOException) when (File.Exists(output)) { return (output, true); }
            return (output, false);
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
        }
    }
}
#endif
