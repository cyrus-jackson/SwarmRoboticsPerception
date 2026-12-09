using System;
using System.Collections.Generic;
using UnityEngine;
#if UNITY_EDITOR
using System.Collections;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Media;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#endif

/// <summary>Records one motion take per column and renders it with the four comparison lighting conditions.</summary>
[DisallowMultipleComponent]
[DefaultExecutionOrder(100)]
public sealed class BaselineRecorder : MonoBehaviour
{
    [Serializable]
    public sealed class MotionOverride
    {
        public SwarmParameterToRecord parameter;
        public float value;
    }

    [Serializable]
    public sealed class ColumnSettings
    {
        public SwarmType motion;
        [Min(1)] public int agentCount = 40;
        [Tooltip("Leave blank for a fresh spawn, or enter an absolute or project-relative SpawnLayout JSON file. A saved layout supplies its agent count.")]
        public string savedLayout;
        [Tooltip("Leave empty to use the motion preset. Enter only the parameters to override.")]
        public List<MotionOverride> motionOverrides = new List<MotionOverride>();
        public List<string> wallsToDisable = new List<string>();
    }

    [Header("Scene")]
    [SerializeField] private UI simulation;
    [SerializeField] private Camera captureCamera;

    [Header("Columns (left to right)")]
    [SerializeField]
    private ColumnSettings[] columns =
    {
        new ColumnSettings { motion = SwarmType.Flocking },
        new ColumnSettings { motion = SwarmType.DensificationV2 },
        new ColumnSettings { motion = SwarmType.Dispersion },
        new ColumnSettings { motion = SwarmType.Random }
    };

    [Header("Combinations Batch")]
    [Tooltip("One to four distinct motions, in column order. Matching Columns entries supply robot counts, motion overrides and walls.")]
    public List<SwarmType> combinationSwarmTypes = new List<SwarmType>
        { SwarmType.Flocking, SwarmType.DensificationV2, SwarmType.Dispersion, SwarmType.Random };
    public SwarmParameterToRecord combinationParameter1 = SwarmParameterToRecord.RandomMovement;
    public float[] combinationParam1Values = { 0f, 40f };
    public SwarmParameterToRecord combinationParameter2 = SwarmParameterToRecord.PerceptionRad;
    public float[] combinationParam2Values = { 1.5f, 4f };
    public SwarmParameterToRecord combinationParameter3 = SwarmParameterToRecord.MaxSpeed;
    public float[] combinationParam3Values = { 1.5f, 3f };
    [Tooltip("Added to RandomMovement sweep values for Random motion only. The default matches SimRecorder.")]
    public float combinationRandomMovementBase = SimRecorder.CombinationRandomMovementBase;

    [Header("Matched Start Batch")]
    [Tooltip("Fresh starting layouts per motion. Each layout is reused across every combination for that motion.")]
    [Min(1)] public int matchedStartLayouts = 1;

    [Header("Swarmalator Lights")]
    [SerializeField, Range(0f, 10f)] private float syncCoupling = 3f;
    [SerializeField, Range(-10f, 0f)] private float nonSyncCoupling = -3f;
    [SerializeField, Min(0.05f)] private float blinkPeriod = 1f;
    [SerializeField, Range(0f, 1f)] private float dutyCycle = 0.5f;
    [SerializeField] private int phaseSeed = 1;

    [Header("Video")]
    [SerializeField, Min(0.1f)] private float duration = 30f;
    [SerializeField, Range(1, 120)] private int frameRate = 30;
    [SerializeField, Min(16)] private int width = 640;
    [SerializeField, Min(16)] private int height = 360;
    [SerializeField] private string outputFolder = BaselineComparisonBatch.DefaultFolder;

    public bool IsRecording { get; private set; }
    public string Status { get; private set; } = "Ready";
    public string LastBatchFolder { get; private set; }

    private void Start()
    {
        if (simulation == null) return;
        simulation.enabled = false;
        if (simulation.trajectoryRecorder != null) simulation.trajectoryRecorder.enabled = false;
        if (FindFirstObjectByType<SwarmLightSyncController>() is SwarmLightSyncController liveController)
            liveController.enabled = false;
    }

    public bool RecordComparison() => StartRecording(combinations: false);

    public bool RecordCombinations() => StartRecording(combinations: true);

    private bool StartRecording(bool combinations)
    {
#if UNITY_EDITOR
        if (!Application.isPlaying || !isActiveAndEnabled || IsRecording) return false;
        IsRecording = true;
        LastBatchFolder = null;
        Status = "Preparing recording…";
        StartCoroutine(RunRecording(combinations));
        return true;
#else
        Status = "Recording is available in Unity Editor Play Mode.";
        return false;
#endif
    }

#if UNITY_EDITOR
    private IEnumerator<object> activeBatch;

    private void OnDisable()
    {
        if (!IsRecording) return;
        StopAllCoroutines();
        FinishRecording();
        Status = "Recording interrupted.";
    }

    private readonly struct AgentPose
    {
        internal readonly Vector2 position;
        internal readonly float angle;

        internal AgentPose(Rigidbody2D body)
        {
            position = body.position;
            angle = body.rotation;
        }
    }

    private IEnumerator RunRecording(bool combinations)
    {
        activeBatch = combinations ? RecordCombinationsBatch() : RecordSingleGrid();
        while (true)
        {
            object next;
            try
            {
                if (!activeBatch.MoveNext()) break;
                next = activeBatch.Current;
            }
            catch (Exception exception)
            {
                Status = "Recording failed. " + exception.Message;
                Debug.LogError($"[BaselineRecorder] {exception}");
                break;
            }
            yield return next;
        }
        FinishRecording();
    }

    private void FinishRecording()
    {
        var batch = activeBatch;
        activeBatch = null;
        IsRecording = false;
        batch?.Dispose();
    }

    private BaselineComparisonBatch CaptureSettings()
    {
        if (simulation == null || simulation.swarmManager == null || captureCamera == null)
            throw new InvalidOperationException("Assign the simulation and capture camera on Baseline Recorder.");
        if (frameRate < 1 || frameRate > 120 || !(duration > 0f) || float.IsInfinity(duration) || width < 16 || height < 16 ||
            width % 2 != 0 || height % 2 != 0 || width > SystemInfo.maxTextureSize || height > SystemInfo.maxTextureSize)
            throw new InvalidOperationException("Use a positive duration, 1–120 fps, and even video dimensions supported by the GPU.");
        if (string.IsNullOrWhiteSpace(outputFolder))
            throw new InvalidOperationException("Enter a recording output folder.");

        return new BaselineComparisonBatch
        {
            width = width,
            height = height,
            frameRate = frameRate,
            frameCount = Mathf.Max(1, Mathf.RoundToInt(duration * frameRate)),
            physicsStep = Time.fixedDeltaTime,
            syncCoupling = Mathf.Clamp(syncCoupling, 0f, 10f),
            nonSyncCoupling = Mathf.Clamp(nonSyncCoupling, -10f, 0f),
            blinkPeriod = Mathf.Max(0.05f, blinkPeriod),
            dutyCycle = Mathf.Clamp01(dutyCycle),
            phaseSeed = phaseSeed
        };
    }

    private string NewBatchFolder() => Path.Combine(BaselineComparisonBatch.ResolvePath(outputFolder),
        $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}");

    private IEnumerator<object> RecordSingleGrid()
    {
        BaselineComparisonBatch manifest = CaptureSettings();
        if (columns == null || columns.Length != BaselineComparisonBatch.ColumnCount)
            throw new InvalidOperationException("Set up four comparison columns.");

        // Snapshot the Inspector settings. Edits during capture apply to the next batch.
        var settings = new ColumnSettings[columns.Length];
        var savedLayouts = new SpawnLayout[columns.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            if (columns[i] == null) throw new InvalidOperationException($"Column {i + 1} has no settings.");
            settings[i] = CopyColumn(columns[i]);
            savedLayouts[i] = ReadLayout(settings[i], i);
            ValidateColumn(settings[i], i);
        }

        string folder = NewBatchFolder();
        using (var grid = RecordGrid(settings, savedLayouts, manifest, folder, ""))
        {
            while (grid.MoveNext()) yield return grid.Current;
        }
        LastBatchFolder = folder;
        Status = "Recorded all 16 clips.";
        Debug.Log($"[BaselineRecorder] {Status} {folder}");
    }

    private IEnumerator<object> RecordCombinationsBatch()
    {
        BaselineComparisonBatch settings = CaptureSettings();
        if (combinationSwarmTypes == null || combinationSwarmTypes.Count < 1 ||
            combinationSwarmTypes.Count > BaselineComparisonBatch.ColumnCount ||
            combinationSwarmTypes.Distinct().Count() != combinationSwarmTypes.Count)
            throw new InvalidOperationException("Choose one to four distinct motions for the combination columns.");
        if (matchedStartLayouts < 1 || !IsFinite(combinationRandomMovementBase))
            throw new InvalidOperationException("Enter a positive layout count and a finite RandomMovement base.");

        var parameters = new[] { combinationParameter1, combinationParameter2, combinationParameter3 };
        if (parameters.Distinct().Count() != parameters.Length || parameters.Any(parameter => !SupportsParameter(parameter)))
            throw new InvalidOperationException("Choose three distinct supported motion parameters for the sweep.");
        float[][] axes = { combinationParam1Values, combinationParam2Values, combinationParam3Values };
        for (int i = 0; i < axes.Length; i++)
        {
            if (axes[i] == null || axes[i].Length == 0 || axes[i].Any(value => !IsFinite(value)))
                throw new InvalidOperationException($"Add at least one finite value for {parameters[i]}.");
            axes[i] = axes[i].Distinct().ToArray();
        }

        float randomBase = combinationRandomMovementBase;
        int repeats = matchedStartLayouts;
        int total = checked(axes[0].Length * axes[1].Length * axes[2].Length * repeats);
        ColumnSettings[] templates = combinationSwarmTypes.Select(motion =>
        {
            ColumnSettings configured = columns?.FirstOrDefault(column => column != null && column.motion == motion);
            return configured == null ? new ColumnSettings { motion = motion } : CopyColumn(configured);
        }).ToArray();
        for (int i = 0; i < templates.Length; i++) ValidateColumn(templates[i], i);

        int randomAxis = Array.IndexOf(parameters, SwarmParameterToRecord.RandomMovement);
        bool usesRandomBase = randomAxis >= 0 && templates.Any(column => column.motion == SwarmType.Random);
        if (usesRandomBase &&
            axes[randomAxis].Any(value => !IsFinite(randomBase + value)))
            throw new InvalidOperationException("The RandomMovement sweep overflows after applying the Random motion offset.");

        string folder = NewBatchFolder();
        yield return null;
        var layouts = new SpawnLayout[repeats][];
        int safetyAxis = Array.IndexOf(parameters, SwarmParameterToRecord.SafetyDistance);
        for (int repeat = 0; repeat < repeats; repeat++)
        {
            layouts[repeat] = new SpawnLayout[templates.Length];
            for (int column = 0; column < templates.Length; column++)
            {
                ColumnSettings template = templates[column];
                Status = $"Preparing layout {repeat + 1}/{repeats} · {BaselineComparisonBatch.MotionLabel(template.motion)}";
                ColumnSettings spawnSettings = CopyColumn(template);
                if (safetyAxis >= 0)
                    spawnSettings.motionOverrides.Add(new MotionOverride
                    { parameter = SwarmParameterToRecord.SafetyDistance, value = axes[safetyAxis].Max() });
                ConfigureSwarm(spawnSettings, null);
                SpawnLayout layout = simulation.CaptureSpawnLayout($"layout_{repeat + 1:00}_column_{column + 1:00}");
                if (layout.Count != template.agentCount)
                    throw new InvalidOperationException($"{template.motion} spawned {layout.Count} of {template.agentCount} robots for layout {repeat + 1}. Adjust the count or safety distance.");
                layouts[repeat][column] = layout;
                yield return null;
            }
        }

        string indexPath = Path.Combine(folder, BaselineCombinationIndex.FileName);
        var index = new BaselineCombinationIndex();
        int combination = 0;
        foreach (float first in axes[0])
            foreach (float second in axes[1])
                foreach (float third in axes[2])
                {
                    combination++;
                    var values = new[] { first, second, third };
                    string valuesLabel = string.Join("  ·  ", parameters.Select((parameter, i) =>
                        $"{parameter} {values[i].ToString("G", CultureInfo.InvariantCulture)}"));
                    if (usesRandomBase)
                        valuesLabel += $"  ·  Random base {randomBase.ToString("G", CultureInfo.InvariantCulture)}";
                    ColumnSettings[] gridColumns = templates.Select(template =>
                    {
                        ColumnSettings column = CopyColumn(template);
                        for (int axis = 0; axis < parameters.Length; axis++)
                            column.motionOverrides.Add(new MotionOverride
                            {
                                parameter = parameters[axis],
                                value = SimRecorder.ResolveCombinationValue(column.motion, parameters[axis], values[axis], randomBase)
                            });
                        return column;
                    }).ToArray();

                    for (int repeat = 0; repeat < repeats; repeat++)
                    {
                        string gridName = $"combination_{combination:000}_layout_{repeat + 1:00}";
                        string label = $"{valuesLabel}  ·  Layout {repeat + 1}/{repeats}";
                        string progress = $"Grid {index.grids.Count + 1}/{total} · ";
                        string gridPath = Path.Combine(folder, gridName);
                        using (var grid = RecordGrid(gridColumns, layouts[repeat], settings.ForGrid(gridColumns.Length, label), gridPath, progress))
                        {
                            while (grid.MoveNext()) yield return grid.Current;
                        }

                        index.grids.Add(gridName);
                        string pendingIndex = indexPath + ".tmp";
                        File.WriteAllText(pendingIndex, JsonUtility.ToJson(index, true));
                        if (File.Exists(indexPath)) File.Replace(pendingIndex, indexPath, null);
                        else File.Move(pendingIndex, indexPath);
                        LastBatchFolder = folder;
                    }
                }
        Status = $"Recorded {total} comparison grids.";
        Debug.Log($"[BaselineRecorder] {Status} {folder}");
    }

    private IEnumerator<object> RecordGrid(ColumnSettings[] settings, SpawnLayout[] savedLayouts,
        BaselineComparisonBatch manifest, string folder, string progress)
    {
        Directory.CreateDirectory(folder);
        SwarmManager swarm = simulation.swarmManager;
        RenderTexture target = null;
        Texture2D pixels = null;
        float originalSize = captureCamera.orthographicSize;

        try
        {
            target = new RenderTexture(manifest.width, manifest.height, 24, RenderTextureFormat.ARGB32);
            if (!target.Create()) throw new InvalidOperationException("Could not create the video render target.");
            pixels = new Texture2D(manifest.width, manifest.height, TextureFormat.RGBA32, false);
            var request = new UniversalRenderPipeline.SingleCameraRequest { destination = target };
            if (!RenderPipeline.SupportsRenderRequest(captureCamera, request))
                throw new InvalidOperationException("The capture camera requires the project's Universal Render Pipeline.");
            float aspect = manifest.width / (float)manifest.height;
            captureCamera.orthographicSize = originalSize * Mathf.Max(1f, (16f / 9f) / aspect);

            // Let the source scene complete startup if recording was requested on its first frame.
            yield return null;

            var fixedUpdate = new WaitForFixedUpdate();
            int lastTick = (int)Math.Ceiling((manifest.frameCount - 1d) / manifest.frameRate / manifest.physicsStep);

            for (int column = 0; column < settings.Length; column++)
            {
                ColumnSettings config = settings[column];
                Status = $"{progress}Capturing motion {column + 1}/{settings.Length} · {BaselineComparisonBatch.MotionLabel(config.motion)}";
                ConfigureSwarm(config, savedLayouts[column]);
                yield return null; // Previous agents are destroyed at the end of the reset frame.
                if (swarm.agents.Length != config.agentCount)
                    throw new InvalidOperationException($"Column {column + 1} spawned {swarm.agents.Length} of {config.agentCount} robots. Change its count, layout, or safety distance.");

                SpawnLayout layout = simulation.CaptureSpawnLayout($"column_{column + 1:00}");
                string layoutFile = layout.layoutId + "_start.json";
                layout.Save(Path.Combine(folder, layoutFile));
                manifest.columns[column] = DescribeColumn(config, layout, layoutFile);

                GameObject[] agents = swarm.agents;
                var bodies = new Rigidbody2D[agents.Length];
                var blinkers = new AgentBlinker[agents.Length];
                var elevations = new float[agents.Length];
                for (int i = 0; i < agents.Length; i++)
                {
                    bodies[i] = agents[i].GetComponent<Rigidbody2D>();
                    blinkers[i] = agents[i].GetComponent<AgentBlinker>();
                    if (bodies[i] == null || blinkers[i] == null)
                        throw new InvalidOperationException("The comparison robot prefab requires a Rigidbody2D and AgentBlinker.");
                    elevations[i] = agents[i].transform.position.z;
                    blinkers[i].DriveClock(0f, 0f);
                    blinkers[i].RefreshLight();
                }

                var poses = new AgentPose[checked((lastTick + 1) * agents.Length)];
                StorePoses(poses, bodies, 0);
                swarm.enabled = true;
                Physics2D.SyncTransforms();
                for (int tick = 1; tick <= lastTick; tick++)
                {
                    yield return fixedUpdate;
                    StorePoses(poses, bodies, tick);
                }
                swarm.enabled = false;
                yield return null;

                foreach (BaselineComparisonBatch.Row row in BaselineComparisonBatch.Rows)
                {
                    Status = $"{progress}Rendering column {column + 1}/{settings.Length} · {manifest.RowLabel(row).Replace('\n', ' ')}";
                    string finalPath = Path.Combine(folder, BaselineComparisonBatch.ClipName(column, row));
                    string partial = Path.ChangeExtension(finalPath, "partial.mp4");
                    using (var encoder = new MediaEncoder(partial, new VideoTrackAttributes
                    {
                        width = (uint)manifest.width,
                        height = (uint)manifest.height,
                        frameRate = new MediaRational(manifest.frameRate),
                        includeAlpha = false,
                        bitRateMode = VideoBitrateMode.High
                    }))
                    {
                        var lights = new ComparisonLights(blinkers, manifest, row);
                        int currentTick = 0;
                        for (int frame = 0; frame < manifest.frameCount; frame++)
                        {
                            double time = frame / (double)manifest.frameRate;
                            double tickPosition = Math.Min(lastTick, time / manifest.physicsStep);
                            int lowerTick = (int)tickPosition;
                            while (currentTick < lowerTick)
                            {
                                lights.Step(poses, ++currentTick * agents.Length, manifest.physicsStep);
                            }
                            RenderFrame(agents, elevations, poses, lights, lowerTick,
                                Math.Min(lastTick, lowerTick + 1), (float)(tickPosition - lowerTick), time);
                            RenderPipeline.SubmitRenderRequest(captureCamera, request);
                            var previousRenderTarget = RenderTexture.active;
                            try
                            {
                                RenderTexture.active = target;
                                pixels.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0, false);
                            }
                            finally
                            {
                                RenderTexture.active = previousRenderTarget;
                            }

                            if (!encoder.AddFrame(pixels))
                                throw new IOException($"Could not encode frame {frame + 1} of {Path.GetFileName(finalPath)}.");
                            yield return null;
                        }
                    }

                    if (!File.Exists(partial) || new FileInfo(partial).Length == 0)
                        throw new IOException($"The encoder did not produce {Path.GetFileName(finalPath)}.");
                    File.Move(partial, finalPath);
                }
            }

            string manifestPath = Path.Combine(folder, BaselineComparisonBatch.ManifestName);
            string pendingManifest = manifestPath + ".tmp";
            File.WriteAllText(pendingManifest, JsonUtility.ToJson(manifest, true));
            File.Move(pendingManifest, manifestPath);
        }
        finally
        {
            if (swarm != null) swarm.enabled = false;
            if (captureCamera != null) captureCamera.orthographicSize = originalSize;
            if (pixels != null) Destroy(pixels);
            if (target != null)
            {
                target.Release();
                Destroy(target);
            }
        }
    }

    private static SpawnLayout ReadLayout(ColumnSettings column, int index)
    {
        if (string.IsNullOrWhiteSpace(column.savedLayout)) return null;
        string path = BaselineComparisonBatch.ResolvePath(column.savedLayout);
        SpawnLayout layout = JsonUtility.FromJson<SpawnLayout>(File.ReadAllText(path));
        if (layout?.positions == null || layout.positions.Count == 0 || layout.positions.Count % 2 != 0 ||
            layout.Count != layout.agentCount || layout.positions.Exists(value => float.IsNaN(value) || float.IsInfinity(value)))
            throw new InvalidDataException($"Column {index + 1} has an invalid spawn layout: {path}");
        column.agentCount = layout.Count;
        return layout;
    }

    private static void ValidateColumn(ColumnSettings column, int index)
    {
        if (column.agentCount < 1 || !Enum.IsDefined(typeof(SwarmType), column.motion))
            throw new InvalidOperationException($"Column {index + 1} requires a motion type and at least one robot.");

        foreach (MotionOverride entry in column.motionOverrides)
        {
            if (entry == null || !IsFinite(entry.value) || !SupportsParameter(entry.parameter))
                throw new InvalidOperationException($"Column {index + 1} contains an unsupported motion parameter override.");
        }
    }

    private static bool IsFinite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

    private static bool SupportsParameter(SwarmParameterToRecord parameter) =>
        Enum.IsDefined(typeof(SwarmParameterToRecord), parameter) &&
        parameter != SwarmParameterToRecord.EnvAvoidance && parameter != SwarmParameterToRecord.ObstacleRadius;

    private static ColumnSettings CopyColumn(ColumnSettings column) =>
        JsonUtility.FromJson<ColumnSettings>(JsonUtility.ToJson(column));

    private void ConfigureSwarm(ColumnSettings column, SpawnLayout savedLayout)
    {
        simulation.SetSwarmType(column.motion);
        simulation.SetRequestedAgentCount(column.agentCount);
        foreach (MotionOverride entry in column.motionOverrides)
            simulation.SetParameter(entry.parameter, entry.value);

        if (savedLayout == null) simulation.ResetScene();
        else
        {
            Transform spawnArea = simulation.ActivateSelectedSpawnArea();
            simulation.SpawnFromLayout(savedLayout, spawnArea != null ? spawnArea.position.z : 0f);
        }
    }

    private BaselineComparisonBatch.Column DescribeColumn(ColumnSettings config, SpawnLayout layout, string layoutFile)
    {
        SwarmManager swarm = simulation.swarmManager;
        return new BaselineComparisonBatch.Column
        {
            motion = config.motion,
            agentCount = layout.Count,
            layoutFile = layoutFile,
            layoutFingerprint = layout.Fingerprint(),
            disabledWalls = simulation.ApplyWallsDisabledByName(config.wallsToDisable),
            motionParameters = new List<MotionOverride>
            {
                new MotionOverride { parameter = SwarmParameterToRecord.Cohesion, value = swarm.cohesionIntensity },
                new MotionOverride { parameter = SwarmParameterToRecord.Separation, value = swarm.separationIntensity },
                new MotionOverride { parameter = SwarmParameterToRecord.Alignment, value = swarm.alignmentIntensity },
                new MotionOverride { parameter = SwarmParameterToRecord.Friction, value = swarm.frictionIntensity },
                new MotionOverride { parameter = SwarmParameterToRecord.RandomMovement, value = swarm.randomMovementIntensity },
                new MotionOverride { parameter = SwarmParameterToRecord.OverlapAvoidance, value = swarm.overlappingAvoidanceIntensity },
                new MotionOverride { parameter = SwarmParameterToRecord.SafetyDistance, value = swarm.safetyDistance },
                new MotionOverride { parameter = SwarmParameterToRecord.MaxSpeed, value = swarm.maxSpeed },
                new MotionOverride { parameter = SwarmParameterToRecord.PerceptionRad, value = swarm.perceptionRadius }
            }
        };
    }

    private static void StorePoses(AgentPose[] poses, Rigidbody2D[] bodies, int tick)
    {
        int offset = tick * bodies.Length;
        for (int i = 0; i < bodies.Length; i++) poses[offset + i] = new AgentPose(bodies[i]);
    }

    private static void RenderFrame(GameObject[] agents, float[] elevations, AgentPose[] poses, ComparisonLights lights,
        int lowerTick, int upperTick, float blend, double time)
    {
        int from = lowerTick * agents.Length;
        int to = upperTick * agents.Length;
        for (int i = 0; i < agents.Length; i++)
        {
            AgentPose a = poses[from + i];
            AgentPose b = poses[to + i];
            Vector2 point = Vector2.LerpUnclamped(a.position, b.position, blend);
            float angle = Mathf.LerpAngle(a.angle, b.angle, blend);
            agents[i].transform.SetPositionAndRotation(new Vector3(point.x, point.y, elevations[i]), Quaternion.Euler(0f, 0f, angle));
        }
        lights.Draw(time);
    }

    private sealed class ComparisonLights
    {
        private readonly AgentBlinker[] blinkers;
        private readonly BaselineComparisonBatch manifest;
        private readonly BaselineComparisonBatch.Row row;
        private readonly SwarmalatorLightSync model;
        private readonly List<SwarmalatorLightSync.Oscillator> oscillators;
        private readonly float coupling;

        internal ComparisonLights(AgentBlinker[] blinkers, BaselineComparisonBatch manifest, BaselineComparisonBatch.Row row)
        {
            this.blinkers = blinkers;
            this.manifest = manifest;
            this.row = row;
            if (row != BaselineComparisonBatch.Row.Sync && row != BaselineComparisonBatch.Row.NonSync) return;

            coupling = row == BaselineComparisonBatch.Row.Sync ? manifest.syncCoupling : manifest.nonSyncCoupling;
            model = new SwarmalatorLightSync();
            var random = new System.Random(manifest.phaseSeed);
            oscillators = new List<SwarmalatorLightSync.Oscillator>(blinkers.Length);
            for (int i = 0; i < blinkers.Length; i++)
            {
                float phase = (float)random.NextDouble();
                random.NextDouble(); // Match the live light controller's second per-robot draw.
                oscillators.Add(new SwarmalatorLightSync.Oscillator(Vector2.zero, phase));
            }
        }

        internal void Step(AgentPose[] poses, int offset, float deltaTime)
        {
            if (oscillators == null) return;
            for (int i = 0; i < oscillators.Count; i++)
                oscillators[i] = new SwarmalatorLightSync.Oscillator(poses[offset + i].position, oscillators[i].Clock);
            if (coupling < 0f) SwarmalatorLightSync.PerturbUnison(oscillators);
            model.Step(oscillators, coupling, deltaTime);
        }

        internal void Draw(double time)
        {
            float cycle = Mathf.Repeat((float)(time / manifest.blinkPeriod), 1f);
            float duty = row == BaselineComparisonBatch.Row.Baseline ? 0f : manifest.dutyCycle;
            for (int i = 0; i < blinkers.Length; i++)
            {
                float phase = oscillators != null ? oscillators[i].Clock : 0f;
                blinkers[i].DriveClock(Mathf.Repeat(cycle + phase, 1f), duty);
                blinkers[i].RefreshLight();
            }
        }
    }
#endif
}
