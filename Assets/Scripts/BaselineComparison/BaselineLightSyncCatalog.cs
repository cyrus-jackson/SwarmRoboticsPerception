using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

/// <summary>Reads complete light comparisons from a recording batch.</summary>
internal sealed class BaselineLightSyncCatalog
{
    internal const string ManifestName = "batch_config.json";
    internal const string TripletBatchType = "lightsync-triplets";
    /// <summary>Synchronous and Random Lights clips that each start from their own random layout.</summary>
    internal const string FreshPairBatchType = "lightsync-fresh-pairs";

    internal enum Condition { Sync, NonSync, Unison, Baseline, NoLight, Synchronous, RandomLights }

    private static readonly Condition[] LegacyOrder =
        { Condition.Sync, Condition.NonSync, Condition.Unison, Condition.Baseline };
    private static readonly Condition[] TripletOrder =
        { Condition.NoLight, Condition.Synchronous, Condition.RandomLights };
    private static readonly Condition[] FreshPairOrder =
        { Condition.Synchronous, Condition.RandomLights };

    internal static string LabelFor(Condition condition) => condition switch
    {
        Condition.NonSync => "Non-Sync",
        Condition.NoLight => "No Light",
        Condition.Synchronous => "Synchronous Lights",
        Condition.RandomLights => "Random Lights",
        _ => condition.ToString()
    };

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
        internal readonly SimRecorder.SimulationConfig[] clips;
        internal readonly Condition[] conditions;
        internal readonly string folder;
        internal readonly int frameRate;

        internal Group(string id, SwarmType motion, Condition[] conditions, string folder, int frameRate)
        {
            this.id = id;
            this.motion = motion;
            this.conditions = conditions;
            clips = new SimRecorder.SimulationConfig[conditions.Length];
            this.folder = folder;
            this.frameRate = frameRate;
        }

        internal bool IsTriplet => conditions == TripletOrder;
        internal bool IsFreshPair => conditions == FreshPairOrder;
        /// <summary>Shown beside its Study 1 clip, grouped by motion and parameters rather than by batch.</summary>
        internal bool HasDotVideo => IsTriplet || IsFreshPair;
        internal int Repeat => clips[0].lightSyncRepeat;
        internal string DotVideo => BaselineComparisonBatch.ResolvePath(clips[0].lightSyncDotVideo);
        internal string Key => HasDotVideo
            ? (IsFreshPair ? "fresh|" : "") +
              FormattableString.Invariant($"{motion}|{clips[0].maxSpeed:R}|{clips[0].perceptionRadius:R}|{clips[0].randomMovement:R}") + ExtraAxes(forKey: true) : id;

        internal string Title => $"{BaselineComparisonBatch.MotionLabel(motion)} · Speed {clips[0].maxSpeed:0.##}" +
            $" · Perception {clips[0].perceptionRadius:0.##} · Noise {clips[0].randomMovement:0.##}" + ExtraAxes(forKey: false);
        internal string Label => HasDotVideo ? Title : $"{Title} · {clips[0].spawnLayoutId}";

        internal string[] ClipPaths => Array.ConvertAll(clips, clip => Path.Combine(folder, clip.fileName + ".mp4"));

        private string ExtraAxes(bool forKey)
        {
            if (!HasDotVideo) return "";
            var clip = clips[0];
            var axes = new[] { (clip.parameter1, clip.parameter1Value), (clip.parameter2, clip.parameter2Value),
                (clip.parameter3, clip.parameter3Value) };
            Array.Sort(axes, (a, b) => StringComparer.Ordinal.Compare(a.Item1, b.Item1));
            string extra = "";
            foreach (var (name, value) in axes)
            {
                if (!Enum.TryParse(name, out SwarmParameterToRecord axis) || axis == SwarmParameterToRecord.MaxSpeed ||
                    axis == SwarmParameterToRecord.PerceptionRad || axis == SwarmParameterToRecord.RandomMovement) continue;
                extra += forKey ? FormattableString.Invariant($"|{axis}:{value:R}") : $" · {axis} {value:0.##}";
            }
            return extra;
        }

        internal bool IsComplete()
        {
            if (Array.Exists(clips, clip => clip == null)) return false;
            var baseline = clips[0];
            foreach (var clip in clips)
                // Fresh pairs start every clip from its own layout on purpose; every other kind shares one.
                if ((!IsFreshPair && (clip.spawnLayoutId != baseline.spawnLayoutId ||
                    clip.spawnLayoutFingerprint != baseline.spawnLayoutFingerprint)) ||
                    clip.perceptionRadius != baseline.perceptionRadius || clip.maxSpeed != baseline.maxSpeed ||
                    clip.randomMovement != baseline.randomMovement || clip.numAgents != baseline.numAgents ||
                    clip.cohesion != baseline.cohesion || clip.separation != baseline.separation ||
                    clip.alignment != baseline.alignment || clip.friction != baseline.friction ||
                    clip.overlapAvoidance != baseline.overlapAvoidance || clip.safetyDistance != baseline.safetyDistance ||
                    clip.lightSyncRepeat != baseline.lightSyncRepeat || clip.lightSyncDotVideo != baseline.lightSyncDotVideo ||
                    !File.Exists(Path.Combine(folder, clip.fileName + ".mp4")))
                    return false;
            return !HasDotVideo || (Repeat > 0 && !string.IsNullOrWhiteSpace(baseline.lightSyncDotVideo) && File.Exists(DotVideo));
        }
    }

    internal sealed class Comparison
    {
        internal readonly List<Group> rows = new List<Group>();
        internal Group First => rows[0];
        internal string Id => First.Key;
        internal string Label => First.Label;
    }

    internal readonly List<Comparison> comparisons = new List<Comparison>();

    internal static bool IsBatchFolder(string folder) => File.Exists(Path.Combine(folder, ManifestName)) ||
        (Directory.Exists(folder) && new DirectoryInfo(folder).Name.Equals("LightSync", StringComparison.OrdinalIgnoreCase));

    internal static BaselineLightSyncCatalog Load(string folder)
    {
        var catalog = new BaselineLightSyncCatalog();
        var byCondition = new Dictionary<string, Comparison>(StringComparer.Ordinal);
        string[] batches = File.Exists(Path.Combine(folder, ManifestName)) ? new[] { folder } : Directory.GetDirectories(folder);
        Array.Sort(batches, (a, b) => StringComparer.Ordinal.Compare(b, a));
        foreach (string batch in batches)
        foreach (Group group in ReadGroups(batch, includeLegacy: batch == folder))
        {
            if (!byCondition.TryGetValue(group.Key, out Comparison comparison))
            {
                comparison = new Comparison();
                byCondition.Add(group.Key, comparison);
                catalog.comparisons.Add(comparison);
            }
            if (comparison.rows.Exists(row => row.Repeat == group.Repeat)) continue;
            if (comparison.rows.Count > 0 && comparison.First.frameRate != group.frameRate)
                throw new InvalidDataException($"The repeats for {group.Title} use different frame rates.");
            comparison.rows.Add(group);
        }
        foreach (Comparison comparison in catalog.comparisons)
            comparison.rows.Sort((a, b) => a.Repeat.CompareTo(b.Repeat));

        if (catalog.comparisons.Count == 0)
            throw new InvalidDataException("This LightSync folder contains no complete comparisons with their source videos.");
        return catalog;
    }

    private static List<Group> ReadGroups(string folder, bool includeLegacy)
    {
        string path = Path.Combine(folder, ManifestName);
        if (!File.Exists(path)) return new List<Group>();
        var manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(path));
        Condition[] order = manifest?.batchType switch
        {
            "lightsync-combinations" when includeLegacy => LegacyOrder,
            TripletBatchType => TripletOrder,
            FreshPairBatchType => FreshPairOrder,
            _ => null
        };
        if (order == null && !includeLegacy) return new List<Group>();
        if (order == null || manifest.frameRate <= 0 || manifest.simulations == null)
            throw new InvalidDataException("Choose a LightSync batch folder.");

        var groups = new List<Group>();
        var byId = new Dictionary<string, Group>(StringComparer.Ordinal);
        foreach (var clip in manifest.simulations)
        {
            if (clip == null || !Enum.TryParse(clip.lightSyncCondition, true, out Condition condition) ||
                !Enum.TryParse(clip.swarmType, out SwarmType motion) ||
                !Enum.IsDefined(typeof(SwarmType), motion) || string.IsNullOrEmpty(clip.fileName) ||
                clip.fileName != Path.GetFileName(clip.fileName)) continue;

            int index = Array.IndexOf(order, condition);
            string suffix = "_lights_" + condition.ToString().ToLowerInvariant();
            if (index < 0 || !clip.fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            string id = clip.fileName.Substring(0, clip.fileName.Length - suffix.Length);
            if (!byId.TryGetValue(id, out Group group))
            {
                group = new Group(id, motion, order, folder, manifest.frameRate);
                byId.Add(id, group);
                groups.Add(group);
            }
            if (group.motion != motion || group.clips[index] != null)
                throw new InvalidDataException($"Conflicting LightSync metadata for {id}.");
            group.clips[index] = clip;
        }

        groups.RemoveAll(group => !group.IsComplete());
        return groups;
    }
}
