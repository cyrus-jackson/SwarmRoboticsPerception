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

/// <summary>
/// Records the Study 2 light clips. Every clip starts from its own fresh random layout, spawned and warmed up the way
/// the Study 1 Combinations batch did it. Only the motion parameters are shared with the matching Study 1 clip, which
/// the Baseline Comparison player shows beside them. As in Study 1, Random is recorded last and each Random clip
/// takes the length of a randomly chosen finished non-Random clip of this batch.
/// </summary>
[DisallowMultipleComponent, RequireComponent(typeof(UI))]
public sealed class LightRecorder : MonoBehaviour
{
    [System.Serializable]
    public sealed class MotionLayout
    {
        public SwarmType motion;
    }

    [Header("Study 1 batch")]
    [SerializeField] private string sourceBatchFolder = "Assets/SimulationRecordings/Combinations/20261009_113950";
    [SerializeField, Tooltip("Study 1 repeats to pair with. Each repeat records one clip per motion, setting and light " +
        "condition, each from its own fresh layout. The Study 1 clip of the same repeat is shown beside them.")]
    private int[] sourceRepeats = { 1 };
    [Tooltip("Motion types to record.")]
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
    [SerializeField, Tooltip("Generates a reproducible light phase seed for each clip.")]
    private int lightSeed = 1;
    [SerializeField, Tooltip("Generates a reproducible seed for each clip's layout and motion.")]
    private int motionSeed = 1;

    [Header("Output")]
    [SerializeField, Tooltip("Folder under the recorder's save folder for Record Light Sync. Recording refuses to start " +
        "if it already holds clips, so a finished study is never overwritten.")]
    private string studyFolder = "LightSync/Study2";

    [Header("Test recording (finalized parameters only)")]
    [Tooltip("Noise for the test batch. Random motion still adds 20, as in Study 1.")]
    public float testRandomMovement = 0f;
    public float testPerceptionRadius = 4f;
    public float testMaxSpeed = 1.5f;

    [ContextMenu("Record Light Sync")]
    public void Record() => Record(test: false);

    /// <summary>Records at the test parameters only, into LightSyncTest instead of LightSync.</summary>
    [ContextMenu("Record Light Sync (Test)")]
    public void RecordTest() => Record(test: true);

    private void Record(bool test)
    {
#if UNITY_EDITOR
        if (!Application.isPlaying || !isActiveAndEnabled) return;
        if (!TryGetComponent(out SimRecorder recorder)) recorder = gameObject.AddComponent<SimRecorder>();
        if (recorder.IsRecording) return;

        UI ui = GetComponent<UI>();
        try
        {
            float[] first = test ? TestValues(combinationParameter1, combinationParam1Values) : combinationParam1Values;
            float[] second = test ? TestValues(combinationParameter2, combinationParam2Values) : combinationParam2Values;
            float[] third = test ? TestValues(combinationParameter3, combinationParam3Values) : combinationParam3Values;
            var source = ReadSource(first, second, third);
            if (ui.swarmManager == null || ui.agentPrefab == null || !ui.agentPrefab.TryGetComponent<AgentBlinker>(out _))
                throw new InvalidOperationException("The scene needs a swarm and an agent prefab with an AgentBlinker.");

            SwarmLightSyncController.EnsureExists();
            var lights = FindAnyObjectByType<SwarmLightSyncController>();
            if (lights == null || !lights.isActiveAndEnabled)
                throw new InvalidOperationException("The scene needs an active light controller.");

            // Test runs get a new timestamped folder each time; the study goes to its one fixed folder.
            string relative = test ? Path.Combine("LightSyncTest", DateTime.Now.ToString("yyyyMMdd_HHmmss_fff")) : studyFolder;
            if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Split('/', '\\').Contains(".."))
                throw new InvalidOperationException("Enter a study folder inside the save folder, such as LightSync/Study2.");
            string folder = Path.Combine(Application.dataPath, recorder.saveFolder, relative);
            if (Directory.Exists(folder) && Directory.EnumerateFiles(folder).Any(file => !file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"'{ProjectPath(folder)}' already holds recordings. Move or rename it, " +
                    "or change Study Folder, before recording again.");

            recorder.uiController = ui;
            recorder.swarmManager = ui.swarmManager;
            recorder.StartMatchedRecordingBatch(() => RecordBatch(recorder, lights, source, folder));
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
    }

    private float[] TestValues(Parameter axis, float[] configured) => axis switch
    {
        Parameter.RandomMovement => new[] { testRandomMovement },
        Parameter.PerceptionRad => new[] { testPerceptionRadius },
        Parameter.MaxSpeed => new[] { testMaxSpeed },
        _ => configured
    };

    /// <summary>Finds the Study 1 clip for every repeat, motion and setting. It supplies the parameters, not the layout.</summary>
    private List<Take> ReadSource(float[] param1Values, float[] param2Values, float[] param3Values)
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
            throw new InvalidDataException("Select each motion type once.");

        Parameter[] axes = { combinationParameter1, combinationParameter2, combinationParameter3 };
        if (axes.Distinct().Count() != axes.Length)
            throw new InvalidDataException("Choose three different sweep parameters.");
        float[] first = ReadAxis(param1Values, axes[0]);
        float[] second = ReadAxis(param2Values, axes[1]);
        float[] third = ReadAxis(param3Values, axes[2]);

        var takes = new List<Take>();
        foreach (int repeat in sourceRepeats)
        foreach (MotionLayout layout in motionLayouts)
        {
            Simulation[] settings = manifest.simulations.Where(entry => entry != null && entry.swarmType == layout.motion.ToString() &&
                ReadRepeat(entry.fileName) == repeat).ToArray();
            if (settings.Length == 0)
                throw new InvalidDataException($"No Study 1 clips for {layout.motion}, repeat {repeat:00}.");
            foreach (float a in first)
            foreach (float b in second)
            foreach (float c in third)
            {
                float x = SimRecorder.ResolveCombinationValue(layout.motion, axes[0], a);
                float y = SimRecorder.ResolveCombinationValue(layout.motion, axes[1], b);
                float z = SimRecorder.ResolveCombinationValue(layout.motion, axes[2], c);
                Simulation[] matches = settings.Where(entry => Mathf.Approximately(ParameterValue(entry, axes[0]), x) &&
                    Mathf.Approximately(ParameterValue(entry, axes[1]), y) && Mathf.Approximately(ParameterValue(entry, axes[2]), z)).ToArray();
                if (matches.Length != 1)
                    throw new InvalidDataException($"Expected one Study 1 clip for {layout.motion}, repeat {repeat:00}, " +
                        $"{axes[0]} {x}, {axes[1]} {y}, {axes[2]} {z}. Found {matches.Length}.");
                Simulation dot = matches[0];
                if (dot.numAgents <= 0 || dot.envAvoidance != 0f || dot.obstacleRadius != 0f)
                    throw new InvalidDataException($"The agent count or obstacle settings cannot reproduce '{dot.fileName}'.");
                string video = DotPath(folder, dot, ".mp4");
                if (!File.Exists(video)) throw new FileNotFoundException($"Missing original Study 1 video '{video}'.");
                takes.Add(new Take { motion = layout.motion, repeat = repeat, settings = dot, video = ProjectPath(video) });
            }
        }

        // Random samples its length from this batch's finished non-Random clips, so it has to come last, as in Study 1.
        // OrderBy is stable, so the other motions keep their configured order.
        if (takes.Any(take => take.motion == SwarmType.Random) && takes.All(take => take.motion == SwarmType.Random))
            throw new InvalidDataException("Random needs at least one other motion type in the batch to sample its length from.");
        return takes.OrderBy(take => take.motion == SwarmType.Random ? 1 : 0).ToList();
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
            throw new InvalidDataException("A Study 1 clip has invalid file metadata.");
        return Path.Combine(folder, clip.fileName + extension);
    }

    private static string ProjectPath(string path)
    {
        string projectPath = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        string relative = Path.GetRelativePath(projectPath, path);
        return relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? path : relative.Replace('\\', '/');
    }

    private static int ReadRepeat(string clipName)
    {
        int index = clipName?.LastIndexOf(RepeatMarker, StringComparison.Ordinal) ?? -1;
        return index >= 0 && int.TryParse(clipName.Substring(index + RepeatMarker.Length), NumberStyles.None,
            CultureInfo.InvariantCulture, out int repeat) ? repeat : 0;
    }

    private static void ConfigureMotion(UI ui, Take take)
    {
        ui.SetRequestedAgentCount(take.settings.numAgents);
        ui.SetParameter(Parameter.Cohesion, take.settings.cohesion);
        ui.SetParameter(Parameter.Separation, take.settings.separation);
        ui.SetParameter(Parameter.Alignment, take.settings.alignment);
        ui.SetParameter(Parameter.Friction, take.settings.friction);
        ui.SetParameter(Parameter.OverlapAvoidance, take.settings.overlapAvoidance);
        ui.SetParameter(Parameter.SafetyDistance, take.settings.safetyDistance);
        ui.SetParameter(Parameter.PerceptionRad, take.settings.perceptionRadius);
        ui.SetParameter(Parameter.MaxSpeed, take.settings.maxSpeed);
        ui.SetParameter(Parameter.RandomMovement, take.settings.randomMovement);
    }

    private IEnumerator RecordBatch(SimRecorder recorder, SwarmLightSyncController lights, List<Take> takes, string folder)
    {
        UI ui = recorder.uiController;
        Random.State previousRandom = Random.state;
        var motionSeeds = new System.Random(motionSeed);
        var lightSeeds = new System.Random(lightSeed);
        bool previousTrajectoryCapture = recorder.captureTrajectories;
        recorder.captureTrajectories = true;
        var manifest = new Manifest
        {
            batchType = BaselineLightSyncCatalog.FreshPairBatchType,
            frameRate = recorder.recordingFrameRate,
            sourceBatchFolder = this.sourceBatchFolder,
            sourceRepeats = takes.Select(take => take.repeat).Distinct().ToArray(),
            layoutSource = "fresh-random-spawn-per-clip",
            motionSource = "live-simulation",
            simulations = new List<Simulation>()
        };

        try
        {
            Directory.CreateDirectory(folder);
            int total = takes.Count * Conditions.Length;
            Debug.Log($"[LightRecorder] Recording {total} clips, each from its own random layout. {folder}", this);
            for (int index = 0; index < takes.Count; index++)
            {
                Take take = takes[index];
                ui.SetSwarmType(take.motion);
                ConfigureMotion(ui, take);
                yield return null;   // let the type switch take effect before spawning into it

                string clipStem = ClipStem(take);
                foreach (var (condition, lightMode) in Conditions)
                {
                    int clipMotionSeed = motionSeeds.Next();
                    int clipLightSeed = lightSeeds.Next();
                    string fileName = ClipName(clipStem, condition);

                    // A fresh random spawn in this motion type's own area, as in Study 1. The seed makes it reproducible.
                    Random.InitState(clipMotionSeed);
                    ui.ResetScene();
                    SpawnLayout layout = ui.CaptureSpawnLayout(fileName + "_layout");
                    layout.Save(Path.Combine(folder, layout.layoutId + ".json"));
                    yield return recorder.PrepareMatchedLayout(layout);

                    Simulation config = DescribeMotion(recorder.swarmManager, take, layout, fileName, index + 1);
                    config.lightSyncCondition = condition.ToString();
                    config.lightSyncBlinkPeriod = blinkPeriod;
                    config.lightSyncDutyCycle = condition == Condition.Synchronous ? dutyCycle : 0f;
                    config.lightSyncMotionSeed = clipMotionSeed;
                    config.lightSyncPhaseSeed = clipLightSeed;
                    DescribeAgent(recorder.swarmManager, config);

                    bool saved = false;
                    // Only the non-Random clips are offered to the sampler; Random clips are never sampled.
                    yield return recorder.RecordFreshMotion(folder, config, manifest.simulations,
                        () => lights.SetRecordingLights(recorder.swarmManager, lightMode, blinkPeriod, dutyCycle, clipLightSeed),
                        () => saved = true);
                    if (!saved) yield break;

                    manifest.simulations.Add(config);
                    File.WriteAllText(Path.Combine(folder, BaselineLightSyncCatalog.ManifestName), JsonUtility.ToJson(manifest, true));
                    Debug.Log($"[LightRecorder] Saved {manifest.simulations.Count}/{total}: {fileName} " +
                        $"(layout {layout.Fingerprint()}). {folder}", this);
                }
            }
            Debug.Log($"[LightRecorder] Finished. Open this folder in the Baseline Comparison player: {ProjectPath(folder)}", this);
        }
        finally
        {
            lights.ClearRecordingLights();
            recorder.captureTrajectories = previousTrajectoryCapture;
            Random.state = previousRandom;
        }
    }

    private string ClipStem(Take take)
    {
        Simulation settings = take.settings;
        string motion = take.motion.ToString().ToLowerInvariant();
        string stem = FormattableString.Invariant($"{motion}_s{settings.maxSpeed:R}_p{settings.perceptionRadius:R}_n{settings.randomMovement:R}");
        Parameter[] axes = { combinationParameter1, combinationParameter2, combinationParameter3 };
        Array.Sort(axes);
        foreach (Parameter axis in axes)
        {
            if (axis == Parameter.MaxSpeed || axis == Parameter.PerceptionRad || axis == Parameter.RandomMovement)
                continue;
            stem += FormattableString.Invariant($"_{axis.ToString().ToLowerInvariant()}{ParameterValue(settings, axis):R}");
        }
        return stem + FormattableString.Invariant($"_r{take.repeat:00}");
    }

    /// <summary>Stores what the agents looked like and which physics material they used, read from a spawned agent.</summary>
    private static void DescribeAgent(SwarmManager swarm, Simulation config)
    {
        GameObject agent = swarm.agents != null ? Array.Find(swarm.agents, candidate => candidate != null) : null;
        if (agent == null) return;

        if (agent.TryGetComponent(out SpriteRenderer body))
        {
            config.agentSprite = body.sprite != null ? body.sprite.name : null;
            config.agentBodyColor = body.color;
        }
        config.agentScale = agent.transform.lossyScale.x;
        if (agent.TryGetComponent(out CircleCollider2D circle))
            config.agentColliderRadius = circle.radius * agent.transform.lossyScale.x;
        // A collider's own material takes precedence over the Rigidbody2D's.
        PhysicsMaterial2D material = circle != null && circle.sharedMaterial != null ? circle.sharedMaterial :
            agent.TryGetComponent(out Rigidbody2D body2D) ? body2D.sharedMaterial : null;
        config.agentPhysicsMaterial = material != null ? material.name : "none (Unity default)";
        config.agentPhysicsFriction = material != null ? material.friction : -1f;
        config.agentPhysicsBounciness = material != null ? material.bounciness : -1f;

        if (agent.TryGetComponent(out AgentBlinker blinker))
        {
            config.lightOnColor = blinker.onColor;
            config.lightSize = blinker.lightSize;
            config.lightOffset = blinker.lightOffset;
            config.lightUnderBody = blinker.lightUnderBody;
            config.lightHalo = blinker.showHalo;
            config.lightHaloSize = blinker.haloSize;
            config.lightHaloIntensity = blinker.haloIntensity;
        }
    }

    private static string ClipName(string stem, Condition condition) => $"{stem}_lights_{condition.ToString().ToLowerInvariant()}";

    private Simulation DescribeMotion(SwarmManager swarm, Take take, SpawnLayout layout, string fileName, int run) => new Simulation
    {
        fileName = fileName,
        variedParameter = "LightSync",
        variedParameterValue = run,
        parameter1 = combinationParameter1.ToString(),
        parameter1Value = ParameterValue(take.settings, combinationParameter1),
        parameter2 = combinationParameter2.ToString(),
        parameter2Value = ParameterValue(take.settings, combinationParameter2),
        parameter3 = combinationParameter3.ToString(),
        parameter3Value = ParameterValue(take.settings, combinationParameter3),
        swarmType = take.motion.ToString(),
        spawnLayoutId = layout.layoutId,
        spawnLayoutFingerprint = layout.Fingerprint(),
        numAgents = swarm.agents.Length,
        requestedAgents = take.settings.numAgents,
        agentSpawnShortfall = swarm.agents.Length != take.settings.numAgents,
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
        lightSyncRepeat = take.repeat,
        lightSyncDotVideo = take.video,
    };

#endif
}
