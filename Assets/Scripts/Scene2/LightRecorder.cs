using UnityEngine;
using Parameter = SwarmParameterToRecord;

#if UNITY_EDITOR
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Condition = BaselineLightSyncCatalog.Condition;
using LightMode = SwarmLightSyncController.RecordingMode;
using Simulation = SimRecorder.SimulationConfig;
using Random = UnityEngine.Random;
#endif

/// <summary>Records live TurtleBot simulations with one shared starting layout per motion type and repeat.</summary>
[DisallowMultipleComponent, RequireComponent(typeof(UI))]
public sealed class LightRecorder : MonoBehaviour
{
    [System.Serializable]
    public sealed class MotionLayout
    {
        public SwarmType motion;
        [Tooltip("Optional dot clip filename or stem. Uses the same settings to choose a layout for each repeat. Empty uses the first clip per motion and repeat.")]
        public string sourceClip;
    }

    [Header("Dot batch and layouts")]
    [SerializeField] private string sourceBatchFolder = "Assets/SimulationRecordings/Combinations/20261009_113950";
    [SerializeField, Tooltip("Record a separate starting layout per motion for each listed dot repeat.")]
    private int[] sourceRepeats = { 1 };
    public MotionLayout[] motionLayouts =
    {
        new MotionLayout { motion = SwarmType.Flocking },
        new MotionLayout { motion = SwarmType.DensificationV2 },
        new MotionLayout { motion = SwarmType.Dispersion },
        new MotionLayout { motion = SwarmType.Random }
    };

    [Header("Parameter sweep")]
    public Parameter combinationParameter1 = Parameter.RandomMovement;
    [Tooltip("Like SimRecorder, Random motion adds 20 to RandomMovement values on any axis.")]
    public float[] combinationParam1Values = { 0f, 40f };
    public Parameter combinationParameter2 = Parameter.PerceptionRad;
    public float[] combinationParam2Values = { 1.5f, 4f };
    public Parameter combinationParameter3 = Parameter.MaxSpeed;
    public float[] combinationParam3Values = { 1.5f, 3f };

    [Header("Lights and random seeds")]
    [SerializeField, Min(0.05f)] private float blinkPeriod = 1f;
    [SerializeField, Range(0.05f, 0.95f)] private float dutyCycle = 0.5f;
    [SerializeField] private int lightSeed = 1;
    [SerializeField, Tooltip("Generates a reproducible motion seed for each independently simulated clip.")]
    private int motionSeed = 1;

    [ContextMenu("Record Light Sync")]
    public void Record()
    {
#if UNITY_EDITOR
        if (!Application.isPlaying || !isActiveAndEnabled) return;
        if (!TryGetComponent(out SimRecorder recorder)) recorder = gameObject.AddComponent<SimRecorder>();
        if (recorder.IsRecording) return;

        UI ui = GetComponent<UI>();
        try
        {
            var source = ReadSource(gameObject.scene.name);
            if (ui.swarmManager == null || ui.agentPrefab == null || !ui.agentPrefab.TryGetComponent<AgentBlinker>(out _))
                throw new InvalidOperationException("The scene needs a swarm and a TurtleBot prefab with an AgentBlinker.");

            SwarmLightSyncController.EnsureExists();
            var lights = FindAnyObjectByType<SwarmLightSyncController>();
            if (lights == null || !lights.isActiveAndEnabled)
                throw new InvalidOperationException("The scene needs an active light controller.");

            recorder.uiController = ui;
            recorder.swarmManager = ui.swarmManager;
            recorder.StartMatchedRecordingBatch(() => RecordBatch(recorder, lights, source));
        }
        catch (Exception exception)
        {
            Debug.LogError($"[LightRecorder] {exception.Message}", this);
        }
#else
        Debug.LogWarning("Light Sync recording is available in Unity Editor Play Mode.", this);
#endif
    }

#if UNITY_EDITOR
    private const string RepeatMarker = "_repeat_";
    private static readonly (Condition condition, LightMode lightMode)[] Conditions =
    {
        (Condition.NoLight, LightMode.NoLight),
        (Condition.Synchronous, LightMode.Synchronous),
        (Condition.RandomLights, LightMode.RandomLights),
    };

    [Serializable]
    private sealed class Manifest
    {
        public string batchType;
        public int frameRate;
        public string sourceBatchFolder;
        public int[] sourceRepeats;
        public string layoutSource;
        public string motionSource;
        public List<Simulation> simulations;
    }

    private sealed class Take
    {
        internal SwarmType motion;
        internal int repeat;
        internal Simulation settings;
        internal string video;
        internal SpawnLayout opening;
    }

    private List<Take> ReadSource(string sceneName)
    {
        string folder = BaselineComparisonBatch.ResolvePath(sourceBatchFolder);
        var manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(Path.Combine(folder, BaselineLightSyncCatalog.ManifestName)));
        if (manifest == null || manifest.batchType != "combinations" || manifest.simulations == null)
            throw new InvalidDataException("Choose an original Combinations batch.");
        if (sourceRepeats == null || sourceRepeats.Length == 0 || sourceRepeats.Any(repeat => repeat < 1) ||
            sourceRepeats.Distinct().Count() != sourceRepeats.Length)
            throw new InvalidDataException("Enter unique, positive source repeats.");
        if (motionLayouts == null || motionLayouts.Length == 0 || motionLayouts.Any(layout => layout == null) ||
            motionLayouts.Select(layout => layout.motion).Distinct().Count() != motionLayouts.Length)
            throw new InvalidDataException("Select each motion type once and choose its layout source.");

        Parameter[] axes = { combinationParameter1, combinationParameter2, combinationParameter3 };
        if (axes.Distinct().Count() != axes.Length)
            throw new InvalidDataException("Choose three different sweep parameters.");
        float[] first = ReadAxis(combinationParam1Values, axes[0]);
        float[] second = ReadAxis(combinationParam2Values, axes[1]);
        float[] third = ReadAxis(combinationParam3Values, axes[2]);
        Parameter[] fixedAxes = new[] { Parameter.RandomMovement, Parameter.PerceptionRad, Parameter.MaxSpeed }
            .Where(axis => !axes.Contains(axis)).ToArray();

        var takes = new List<Take>();
        foreach (int repeat in sourceRepeats)
        foreach (MotionLayout layout in motionLayouts)
        {
            Simulation[] settings = manifest.simulations.Where(entry => entry != null && entry.swarmType == layout.motion.ToString() &&
                ReadRepeat(entry.fileName) == repeat).ToArray();
            string chosen = LayoutClipKey(layout.sourceClip);
            Simulation anchor = string.IsNullOrEmpty(chosen) ? settings.FirstOrDefault() :
                Array.Find(settings, entry => LayoutClipKey(entry.fileName) == chosen);
            if (anchor == null)
                throw new InvalidDataException($"No layout source for {layout.motion}, repeat {repeat:00}.");
            SpawnLayout opening = ReadOpening(folder, anchor, sceneName);
            Simulation[] candidates = settings.Where(entry => fixedAxes.All(axis =>
                Mathf.Approximately(ParameterValue(entry, axis), ParameterValue(anchor, axis)))).ToArray();
            foreach (float a in first)
            foreach (float b in second)
            foreach (float c in third)
            {
                float x = SimRecorder.ResolveCombinationValue(layout.motion, axes[0], a);
                float y = SimRecorder.ResolveCombinationValue(layout.motion, axes[1], b);
                float z = SimRecorder.ResolveCombinationValue(layout.motion, axes[2], c);
                Simulation[] matches = candidates.Where(entry => Mathf.Approximately(ParameterValue(entry, axes[0]), x) &&
                    Mathf.Approximately(ParameterValue(entry, axes[1]), y) && Mathf.Approximately(ParameterValue(entry, axes[2]), z)).ToArray();
                if (matches.Length != 1)
                    throw new InvalidDataException($"Expected one dot clip for {layout.motion}, repeat {repeat:00}, " +
                        $"{axes[0]} {x}, {axes[1]} {y}, {axes[2]} {z}. Found {matches.Length}.");
                Simulation dot = matches[0];
                if (dot.numAgents != opening.Count || dot.envAvoidance != 0f || dot.obstacleRadius != 0f ||
                    (layout.motion == SwarmType.Random && (!float.IsFinite(dot.recordedMotionDuration) || dot.recordedMotionDuration <= 0f)))
                    throw new InvalidDataException($"The layout, duration, or obstacle settings cannot reproduce '{dot.fileName}'.");
                string video = DotPath(folder, dot, ".mp4");
                if (!File.Exists(video)) throw new FileNotFoundException($"Missing original dot video '{video}'.");
                takes.Add(new Take { motion = layout.motion, repeat = repeat, settings = dot, opening = opening, video = ProjectPath(video) });
            }
        }
        return takes;
    }

    private static float[] ReadAxis(float[] values, Parameter axis)
    {
        if (values == null || values.Length == 0 || values.Any(value => !float.IsFinite(value)))
            throw new InvalidDataException($"Enter finite values for {axis}.");
        return values.Distinct().ToArray();
    }

    private static float ParameterValue(Simulation settings, Parameter axis) => axis switch
    {
        Parameter.Cohesion => settings.cohesion,
        Parameter.Separation => settings.separation,
        Parameter.Alignment => settings.alignment,
        Parameter.Friction => settings.friction,
        Parameter.OverlapAvoidance => settings.overlapAvoidance,
        Parameter.SafetyDistance => settings.safetyDistance,
        Parameter.RandomMovement => settings.randomMovement,
        Parameter.PerceptionRad => settings.perceptionRadius,
        Parameter.MaxSpeed => settings.maxSpeed,
        Parameter.EnvAvoidance => settings.envAvoidance,
        Parameter.ObstacleRadius => settings.obstacleRadius,
        _ => throw new ArgumentOutOfRangeException(nameof(axis), axis, "Unknown sweep parameter.")
    };

    private static string DotPath(string folder, Simulation clip, string extension)
    {
        if (string.IsNullOrEmpty(clip.fileName) || Path.GetFileName(clip.fileName) != clip.fileName)
            throw new InvalidDataException("A dot clip has invalid file metadata.");
        return Path.Combine(folder, clip.fileName + extension);
    }

    private static string ProjectPath(string path)
    {
        string projectPath = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        string relative = Path.GetRelativePath(projectPath, path);
        return relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? path : relative.Replace('\\', '/');
    }

    private static SpawnLayout ReadOpening(string folder, Simulation clip, string sceneName)
    {
        SwarmTrajectory trajectory = SwarmTrajectory.Load(DotPath(folder, clip, ".json"));
        if (trajectory == null || trajectory.AgentCount != clip.numAgents || trajectory.header.sceneName != sceneName ||
            string.IsNullOrEmpty(clip.spawnLayoutId))
            throw new InvalidDataException($"The layout for '{clip.fileName}' does not match the scene or agent count.");
        var opening = new SpawnLayout
        {
            layoutId = clip.spawnLayoutId + "_opening",
            sceneName = sceneName,
            swarmType = clip.swarmType,
            agentCount = trajectory.AgentCount,
        };
        for (int agent = 0; agent < opening.agentCount; agent++)
        {
            Vector2 point = trajectory.GetPosition(0, agent);
            opening.positions.Add(point.x);
            opening.positions.Add(point.y);
        }
        return opening;
    }

    private static int ReadRepeat(string clipName)
    {
        int index = clipName?.LastIndexOf(RepeatMarker, StringComparison.Ordinal) ?? -1;
        return index >= 0 && int.TryParse(clipName.Substring(index + RepeatMarker.Length), NumberStyles.None,
            CultureInfo.InvariantCulture, out int repeat) ? repeat : 0;
    }

    private static string LayoutClipKey(string path)
    {
        string name = Path.GetFileName(path?.Trim());
        string extension = Path.GetExtension(name);
        if (string.Equals(extension, ".json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(extension, ".mp4", StringComparison.OrdinalIgnoreCase))
            name = Path.GetFileNameWithoutExtension(name);
        return ReadRepeat(name) > 0 ? name.Substring(0, name.LastIndexOf(RepeatMarker, StringComparison.Ordinal)) : name;
    }

    private static void ConfigureMotion(UI ui, Take dot)
    {
        ui.SetRequestedAgentCount(dot.opening.Count);
        ui.SetParameter(Parameter.Cohesion, dot.settings.cohesion);
        ui.SetParameter(Parameter.Separation, dot.settings.separation);
        ui.SetParameter(Parameter.Alignment, dot.settings.alignment);
        ui.SetParameter(Parameter.Friction, dot.settings.friction);
        ui.SetParameter(Parameter.OverlapAvoidance, dot.settings.overlapAvoidance);
        ui.SetParameter(Parameter.SafetyDistance, dot.settings.safetyDistance);
        ui.SetParameter(Parameter.PerceptionRad, dot.settings.perceptionRadius);
        ui.SetParameter(Parameter.MaxSpeed, dot.settings.maxSpeed);
        ui.SetParameter(Parameter.RandomMovement, dot.settings.randomMovement);
    }

    private static bool HasMatchingOpening(SwarmTrajectory trajectory, SpawnLayout opening)
    {
        if (trajectory.AgentCount != opening.Count) return false;
        for (int agent = 0; agent < opening.Count; agent++)
            if ((trajectory.GetPosition(0, agent) - opening.GetPosition(agent)).sqrMagnitude > 1e-10f) return false;
        return true;
    }

    private IEnumerator RecordBatch(SimRecorder recorder, SwarmLightSyncController lights, List<Take> takes)
    {
        UI ui = recorder.uiController;
        Random.State previousRandom = Random.state;
        var motionSeeds = new System.Random(motionSeed);
        bool previousTrajectoryCapture = recorder.captureTrajectories;
        recorder.captureTrajectories = true;
        string folder = Path.Combine(Application.dataPath, recorder.saveFolder, "LightSync", DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
        var manifest = new Manifest
        {
            batchType = BaselineLightSyncCatalog.TripletBatchType,
            frameRate = recorder.recordingFrameRate,
            sourceBatchFolder = this.sourceBatchFolder,
            sourceRepeats = takes.Select(take => take.repeat).Distinct().ToArray(),
            layoutSource = "single-dot-opening-per-motion-and-repeat",
            motionSource = "live-simulation",
            simulations = new List<Simulation>()
        };

        try
        {
            Directory.CreateDirectory(folder);
            string repeatList = string.Join(", ", manifest.sourceRepeats.Select(repeat => repeat.ToString("00")));
            Debug.Log($"[LightRecorder] Recording {takes.Count * Conditions.Length} clips for source repeats {repeatList}. {folder}", this);
            var savedLayouts = new HashSet<(SwarmType motion, int repeat)>();
            foreach (Take dot in takes)
            {
                int run = manifest.simulations.Count / Conditions.Length + 1;
                if (savedLayouts.Add((dot.motion, dot.repeat)))
                    dot.opening.Save(Path.Combine(folder, $"{dot.motion.ToString().ToLowerInvariant()}_repeat_{dot.repeat:00}_layout.json"));
                ui.SetSwarmType(dot.motion);
                ConfigureMotion(ui, dot);
                yield return recorder.PrepareMatchedLayout(dot.opening);
                var triplet = new List<Simulation>(Conditions.Length);
                string clipStem = ClipStem(dot);
                foreach (var (condition, lightMode) in Conditions)
                {
                    int clipMotionSeed = motionSeeds.Next();
                    ui.SpawnFromLayout(dot.opening);
                    Simulation config = DescribeMotion(recorder.swarmManager, dot, ClipName(clipStem, condition), run);
                    config.lightSyncCondition = condition.ToString();
                    config.lightSyncBlinkPeriod = condition != Condition.NoLight ? blinkPeriod : 0f;
                    config.lightSyncDutyCycle = condition == Condition.Synchronous ? dutyCycle : 0f;
                    config.lightSyncMotionSeed = clipMotionSeed;

                    bool saved = false;
                    yield return recorder.RecordMatchedMotion(folder, config, dot.motion == SwarmType.Random ? dot.settings : null,
                        () =>
                        {
                            Random.InitState(clipMotionSeed);
                            lights.SetRecordingLights(recorder.swarmManager, lightMode, blinkPeriod, dutyCycle, lightSeed);
                        }, () => saved = true);
                    if (!saved) yield break;

                    SwarmTrajectory trajectory = SwarmTrajectory.Load(Path.Combine(folder, config.fileName + ".json"));
                    if (trajectory == null || !HasMatchingOpening(trajectory, dot.opening))
                    {
                        Debug.LogError($"[LightRecorder] '{config.fileName}' did not open at the positions of '{dot.opening.layoutId}'.", this);
                        yield break;
                    }
                    triplet.Add(config);
                }

                manifest.simulations.AddRange(triplet);
                File.WriteAllText(Path.Combine(folder, BaselineLightSyncCatalog.ManifestName), JsonUtility.ToJson(manifest, true));
                Debug.Log($"[LightRecorder] Verified {run}/{takes.Count} live triplets: {dot.motion}, repeat {dot.repeat:00}, radius {dot.settings.perceptionRadius}, speed {dot.settings.maxSpeed}, noise {dot.settings.randomMovement}. {folder}", this);
            }
        }
        finally
        {
            lights.ClearRecordingLights();
            recorder.captureTrajectories = previousTrajectoryCapture;
            Random.state = previousRandom;
        }
    }

    private string ClipStem(Take dot)
    {
        Simulation settings = dot.settings;
        string motion = dot.motion.ToString().ToLowerInvariant();
        string stem = FormattableString.Invariant($"{motion}_s{settings.maxSpeed:R}_p{settings.perceptionRadius:R}_n{settings.randomMovement:R}");
        Parameter[] axes = { combinationParameter1, combinationParameter2, combinationParameter3 };
        Array.Sort(axes);
        foreach (Parameter axis in axes)
        {
            if (axis == Parameter.MaxSpeed || axis == Parameter.PerceptionRad || axis == Parameter.RandomMovement)
                continue;
            stem += FormattableString.Invariant($"_{axis.ToString().ToLowerInvariant()}{ParameterValue(settings, axis):R}");
        }
        return stem + FormattableString.Invariant($"_r{dot.repeat:00}");
    }

    private static string ClipName(string stem, Condition condition) => $"{stem}_lights_{condition.ToString().ToLowerInvariant()}";

    private Simulation DescribeMotion(SwarmManager swarm, Take dot, string fileName, int run) => new Simulation
    {
        fileName = fileName,
        variedParameter = "LightSync",
        variedParameterValue = run,
        parameter1 = combinationParameter1.ToString(),
        parameter1Value = ParameterValue(dot.settings, combinationParameter1),
        parameter2 = combinationParameter2.ToString(),
        parameter2Value = ParameterValue(dot.settings, combinationParameter2),
        parameter3 = combinationParameter3.ToString(),
        parameter3Value = ParameterValue(dot.settings, combinationParameter3),
        swarmType = dot.opening.swarmType,
        spawnLayoutId = dot.opening.layoutId,
        spawnLayoutFingerprint = dot.opening.Fingerprint(),
        numAgents = swarm.agents.Length,
        requestedAgents = dot.opening.Count,
        agentSpawnShortfall = swarm.agents.Length != dot.opening.Count,
        obstacleName = swarm.centralObstacle != null ? swarm.centralObstacle.name : null,
        perceptionRadius = swarm.perceptionRadius,
        maxSpeed = swarm.maxSpeed,
        randomMovement = swarm.randomMovementIntensity,
        cohesion = swarm.cohesionIntensity,
        separation = swarm.separationIntensity,
        alignment = swarm.alignmentIntensity,
        friction = swarm.frictionIntensity,
        overlapAvoidance = swarm.overlappingAvoidanceIntensity,
        safetyDistance = swarm.safetyDistance,
        lightSyncPhaseSeed = lightSeed,
        lightSyncRepeat = dot.repeat,
        lightSyncDotVideo = dot.video,
    };

#endif
}
