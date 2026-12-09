using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

[Serializable]
internal sealed class BaselineComparisonBatch
{
    internal const int ColumnCount = 4;
    internal const string ManifestName = "comparison.json";
    internal const string DefaultFolder = "SimulationRecordings/Baseline Comparison";

    internal enum Row { Sync, NonSync, Unison, Baseline }

    internal static readonly Row[] Rows = { Row.Sync, Row.NonSync, Row.Unison, Row.Baseline };

    [Serializable]
    internal sealed class Column
    {
        public SwarmType motion;
        public int agentCount;
        public string layoutFile;
        public string layoutFingerprint;
        public string label;
        public List<BaselineRecorder.MotionOverride> motionParameters;
        public List<string> disabledWalls;
    }

    public int version = 1;
    public int width;
    public int height;
    public int frameRate;
    public int frameCount;
    public float physicsStep;
    public float syncCoupling;
    public float nonSyncCoupling;
    public float blinkPeriod;
    public float dutyCycle;
    public int phaseSeed;
    public string label;
    public Column[] columns = new Column[ColumnCount];

    internal BaselineComparisonBatch ForGrid(int columnCount, string gridLabel)
    {
        var grid = (BaselineComparisonBatch)MemberwiseClone();
        grid.columns = new Column[columnCount];
        grid.label = gridLabel;
        return grid;
    }

    internal string RowLabel(Row row)
    {
        switch (row)
        {
            case Row.Sync: return $"Sync K={syncCoupling:+0.##;-0.##;0}";
            case Row.NonSync: return $"Non-Sync K={nonSyncCoupling:+0.##;-0.##;0}";
            case Row.Unison: return "Unison";
            default: return "Baseline";
        }
    }

    internal static string MotionLabel(SwarmType motion) =>
        motion == SwarmType.DensificationV2 ? "Densification V2" : motion.ToString();

    internal static string ClipName(int column, Row row) => $"{column + 1:00}_{row}.mp4";

    internal static string ResolvePath(string path) =>
        Path.GetFullPath(Path.Combine(Application.dataPath, "..", path.Trim()));
}

[Serializable]
internal sealed class BaselineCombinationIndex
{
    internal const string FileName = "combinations.json";

    public List<string> grids = new List<string>();
}
