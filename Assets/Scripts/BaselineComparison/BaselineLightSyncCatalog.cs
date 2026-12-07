using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using Row = BaselineComparisonBatch.Row;

/// <summary>Reads the four light conditions for each motion, parameter combination, and spawn layout.</summary>
internal sealed class BaselineLightSyncCatalog
{
    internal const string ManifestName = "batch_config.json";

    [Serializable]
    private sealed class Manifest
    {
        public string batchType;
        public int frameRate;
        public SimRecorder.SimulationConfig[] simulations;
    }

    internal sealed class Group
    {
        internal readonly string id;
        internal readonly SwarmType motion;
        internal readonly SimRecorder.SimulationConfig[] clips = new SimRecorder.SimulationConfig[BaselineComparisonBatch.Rows.Length];

        internal Group(string id, SwarmType motion)
        {
            this.id = id;
            this.motion = motion;
        }

        internal SimRecorder.SimulationConfig Baseline => clips[(int)Row.Baseline];

        internal string Parameters =>
            $"Randomness {Baseline.randomMovement:0.##} · Radius {Baseline.perceptionRadius:0.##} · Speed {Baseline.maxSpeed:0.##}";

        internal string Label =>
            $"{BaselineComparisonBatch.MotionLabel(motion)} · {Parameters} · {Baseline.spawnLayoutId}";

        internal bool IsComplete(string folder)
        {
            if (Baseline == null) return false;
            foreach (var clip in clips)
                if (clip == null || clip.spawnLayoutId != Baseline.spawnLayoutId ||
                    clip.spawnLayoutFingerprint != Baseline.spawnLayoutFingerprint ||
                    !File.Exists(Path.Combine(folder, clip.fileName + ".mp4")))
                    return false;
            return true;
        }
    }

    internal readonly List<Group> groups = new List<Group>();
    internal int FrameRate { get; private set; }

    internal static BaselineLightSyncCatalog Load(string folder)
    {
        var manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(Path.Combine(folder, ManifestName)));
        if (manifest == null || manifest.batchType != "lightsync-combinations" ||
            manifest.frameRate <= 0 || manifest.simulations == null)
            throw new InvalidDataException("Choose a SimRecorder LightSync batch folder.");

        var catalog = new BaselineLightSyncCatalog { FrameRate = manifest.frameRate };
        var byId = new Dictionary<string, Group>(StringComparer.Ordinal);
        foreach (var clip in manifest.simulations)
        {
            if (clip == null || !Enum.TryParse(clip.lightSyncCondition, true, out Row row) ||
                !Enum.IsDefined(typeof(Row), row) || !Enum.TryParse(clip.swarmType, out SwarmType motion) ||
                !Enum.IsDefined(typeof(SwarmType), motion) || string.IsNullOrEmpty(clip.fileName) ||
                clip.fileName != Path.GetFileName(clip.fileName)) continue;

            string suffix = "_lights_" + row.ToString().ToLowerInvariant();
            if (!clip.fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            string id = clip.fileName.Substring(0, clip.fileName.Length - suffix.Length);
            if (!byId.TryGetValue(id, out Group group))
            {
                group = new Group(id, motion);
                byId.Add(id, group);
                catalog.groups.Add(group);
            }
            if (group.motion != motion || group.clips[(int)row] != null)
                throw new InvalidDataException($"Conflicting LightSync metadata for {id}.");
            group.clips[(int)row] = clip;
        }

        catalog.groups.RemoveAll(group => !group.IsComplete(folder));
        if (catalog.groups.Count == 0)
            throw new InvalidDataException("This LightSync batch contains no complete four-condition comparisons.");
        return catalog;
    }
}
