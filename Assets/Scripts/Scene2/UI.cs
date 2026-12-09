using UnityEngine;
using UnityEngine.InputSystem;
using System.Collections;
using System.Collections.Generic;
using System.Text.RegularExpressions;

public enum SwarmType
{
    Flocking,
    Densification,
    Random,
    Dispersion,
    DensificationV2
}

public enum AgentSpawnType
{
    Grid,
    Random,
    Spiral,
    Chain
}

/// <summary>Controls swarm presets, spawning, visualization, and recording from the runtime panel.</summary>
public class UI : MonoBehaviour
{
    private Coroutine densificationTerminationDebug;

    [Header("Swarm Setup")]
    public GameObject agentPrefab;
    public SwarmManager swarmManager;

    [Tooltip("List of possible spawn areas in the scene")]
    public Transform[] spawnAreas;

    [Header("Obstacle Setup")]
    [Tooltip("Obstacles in the scene. Only element 0 is treated as the default obstacle.")]
    public List<Transform> obstacles = new List<Transform>();

    [Header("Obstacle Spawn Setup")]
    [Tooltip("Possible spawn locations for the default obstacle.")]
    public List<Transform> obstacleSpawnLocations = new List<Transform>();

    [Tooltip("List of possible common fates in the scene")]
    public Transform[] commonFates;

    [Header("Dispersion Setup")]
    [Tooltip("The circular spawn area for Dispersion type")]
    public Transform circleSpawnArea;

    [Header("Densification Setup")]
    [Tooltip("The spawn area specifically for Densification type")]
    public Transform densificationSpawnArea;
    [Tooltip("The common fate specifically for Densification type")]
    public Transform densificationCommonFate;

    [Header("Flocking Setup")]
    [Tooltip("The spawn area specifically for Flocking type")]
    public Transform flockingSpawnArea;
    [Tooltip("The common fate specifically for Flocking type")]
    public Transform flockingCommonFate;

    [Header("Trajectory Capture")]
    [Tooltip("Records every agent's pose and velocity per frame for replay. Added to the SwarmManager object automatically if left empty.")]
    public SwarmTrajectoryRecorder trajectoryRecorder;

    [Header("Density Rule")]
    [Tooltip("Density monitor used by the density end condition. Added to the SwarmManager object automatically if left empty.")]
    public SwarmDensityMonitor densityMonitor;
    [Tooltip("Target ratio shown and tuned in the play mode panel. Below 1 means contract to that fraction of the starting spread, above 1 means expand to that multiple.")]
    public float densityTargetRatio = 0.4f;
    [Tooltip("Show the live density readout in the panel while playing outside of a recording.")]
    public bool showDensityReadout = true;

    [Header("Wall Setup")]
    [Tooltip("Walls in the scene. Recording rules can disable individual walls by name per motion type.")]
    public List<Transform> walls = new List<Transform>();
    [Tooltip("Optional parent (e.g. the 'Walls' object). Its children are added to the wall list on Start.")]
    public Transform wallsRoot;

    [Header("Goal Area Setup (per motion type)")]
    [Tooltip("Target region for Flocking. Agents inside are counted; can end a recording early.")]
    public Transform flockingGoalArea;
    [Tooltip("Target region for Densification.")]
    public Transform densificationGoalArea;
    [Tooltip("Target region for Random.")]
    public Transform randomGoalArea;
    [Tooltip("Target region for Dispersion.")]
    public Transform dispersionGoalArea;
    [Tooltip("Hide the inactive goal areas so only the current type's area is visible in the recording.")]
    public bool hideInactiveGoalAreas = true;

    public bool showUI = true;
    private bool isRunning = false;
    List<GameObject> agentsInRange = new List<GameObject>();

    private int uiNumberOfAgents = 40;
    private List<GameObject> activeAgents = new List<GameObject>();

    // UI Configuration values
    private SwarmType selectedSwarmType = SwarmType.Densification;
    private AgentSpawnType selectedSpawnType = AgentSpawnType.Random;
    private int selectedSpawnAreaIndex = 0;
    private int selectedCommonFateIndex = 0;

    private float uiCohesion = 5.0f;
    private float uiSeparation = 1.0f;
    private float uiAlignment = 2.0f;
    private float uiFriction = 0.5f;
    private float uiRandomMvmt = 0.0f;
    private float uiNeighbourSpread = 1.0f;

    private float uiOverlapAvoid = 10.0f;
    private float uiSafetyDist = 0.36f;

    private float uiPerceptionRad = 0.2f;
    private float uiMaxSpeed = 1.5f;
    private bool uiShowPerceptionRadius = false;
    private readonly DirectionsPanel directionsPanel = new DirectionsPanel();
    private bool uiShowDensityArea = false;
    private Vector2 scrollPosition;
    private Texture2D bgTexture;

    void Start()
    {
        SwarmTrajectoryPlayer player = GetComponent<SwarmTrajectoryPlayer>();
        if (player != null && player.isActiveAndEnabled && player.enterReplayOnStart) return;
        if (swarmManager != null)
        {
            swarmManager.enabled = false;
        }

        CollectWallsFromRoot();
        EnsureDensityMonitor();
        ApplyPreset(selectedSwarmType);
        ResetScene();
    }

    /// <summary>Finds or adds the density monitor on the SwarmManager object and links it up.</summary>
    private void EnsureDensityMonitor()
    {
        if (swarmManager == null) return;

        if (densityMonitor == null)
        {
            densityMonitor = swarmManager.GetComponent<SwarmDensityMonitor>();
            if (densityMonitor == null)
            {
                densityMonitor = swarmManager.gameObject.AddComponent<SwarmDensityMonitor>();
            }
        }

        densityMonitor.swarmManager = swarmManager;
        swarmManager.densityMonitor = densityMonitor;

        EnsureTrajectoryRecorder();
    }

    /// <summary>Finds or adds the trajectory recorder alongside the SwarmManager and links it up.</summary>
    private void EnsureTrajectoryRecorder()
    {
        if (swarmManager == null) return;

        if (trajectoryRecorder == null)
        {
            trajectoryRecorder = swarmManager.GetComponent<SwarmTrajectoryRecorder>();
            if (trajectoryRecorder == null)
            {
                trajectoryRecorder = swarmManager.gameObject.AddComponent<SwarmTrajectoryRecorder>();
            }
        }

        trajectoryRecorder.swarmManager = swarmManager;
        trajectoryRecorder.uiController = this;
    }

    /// <summary>Adds the children of wallsRoot to the wall list, skipping duplicates.</summary>
    private void CollectWallsFromRoot()
    {
        if (wallsRoot == null) return;

        if (walls == null) walls = new List<Transform>();

        foreach (Transform child in wallsRoot)
        {
            if (child != null && !walls.Contains(child))
            {
                walls.Add(child);
            }
        }
    }

    /// <summary>
    /// Re-applies the panel's settings to the swarm manager. Used by the replay player to put the
    /// live goal area and parameters back after it has borrowed the scene.
    /// </summary>
    public void ApplySettingsToManager()
    {
        UpdateSwarmManager();
    }

    /// <summary>
    /// Shows the goal area belonging to a given motion type without changing the live selection,
    /// so a replay can present the scene the recording was made in.
    /// </summary>
    public void ShowGoalAreaForType(SwarmType type)
    {
        Transform wanted = GetGoalAreaTransformForType(type);

        Transform[] allGoalAreas = { flockingGoalArea, densificationGoalArea, randomGoalArea, dispersionGoalArea };
        foreach (Transform area in allGoalAreas)
        {
            if (area != null) area.gameObject.SetActive(area == wanted);
        }
    }

    /// <summary>
    /// Snapshots where the agents currently are, so later runs can start from the same
    /// arrangement.
    /// </summary>
    public SpawnLayout CaptureSpawnLayout(string layoutId)
    {
        Transform area = GetActiveSpawnAreaForType(selectedSwarmType);

        return SpawnLayout.FromAgents(
            activeAgents,
            UnityEngine.SceneManagement.SceneManager.GetActiveScene().name,
            selectedSwarmType.ToString(),
            selectedSpawnType.ToString(),
            area != null ? area.name : null,
            layoutId);
    }

    /// <summary>
    /// Rebuilds the swarm at exactly the positions in a saved layout, bypassing the random spawn
    /// routine. Everything else about a reset still happens: obstacle placement, walls, goal area,
    /// agent naming and the manager caches.
    /// </summary>
    public void SpawnFromLayout(SpawnLayout layout) => SpawnFromLayout(layout, 0f);

    internal void SpawnFromLayout(SpawnLayout layout, float elevation)
    {
        if (layout == null || layout.Count == 0)
        {
            Debug.LogError("UI: cannot spawn from an empty layout.");
            return;
        }

        if (agentPrefab == null)
        {
            Debug.LogError("UI: no agent prefab assigned.");
            return;
        }

        isRunning = false;
        if (swarmManager != null) swarmManager.enabled = false;

        SyncDefaultObstacleActiveState();
        PlaceDefaultObstacleAtDefaultSpawnLocation();
        EnableAllWalls();

        foreach (var agent in activeAgents)
        {
            if (agent != null) Destroy(agent);
        }
        activeAgents.Clear();

        for (int i = 0; i < layout.Count; i++)
        {
            Vector2 p = layout.GetPosition(i);
            activeAgents.Add(Instantiate(agentPrefab, new Vector3(p.x, p.y, elevation), Quaternion.identity));
        }

        FinaliseSpawn($"layout {layout.layoutId}");
    }

    /// <summary>
    /// Naming, warnings and manager wiring that must happen however the agents were placed.
    /// Shared by the random spawn routine and by SpawnFromLayout.
    /// </summary>
    private void FinaliseSpawn(string source)
    {
        // Stable, unique names so trajectory recordings can identify each agent across frames.
        for (int i = 0; i < activeAgents.Count; i++)
        {
            if (activeAgents[i] != null) activeAgents[i].name = $"Agent_{i:D3}";
        }

        if (activeAgents.Count < uiNumberOfAgents)
        {
            Debug.LogWarning($"UI: {selectedSwarmType} spawned only {activeAgents.Count} of " +
                             $"{uiNumberOfAgents} agents from {source}. " +
                             $"The spawn area may be too small for the safety distance " +
                             $"({uiSafetyDist:F2}), or the agent's physical obstacle clearance " +
                             $"may be blocking positions.");
        }
        else
        {
            Debug.Log($"UI: {selectedSwarmType} spawned {activeAgents.Count} agents ({source}).");
        }

        if (swarmManager != null)
        {
            swarmManager.agents = activeAgents.ToArray();
            swarmManager.RebuildAgentCache();
            directionsPanel.ApplyToNewSwarm(swarmManager);
            UpdateSwarmManager();

            if (ActiveGoalArea != null) ActiveGoalArea.ResetTracking();
            if (densityMonitor != null) densityMonitor.ResetTracking();
        }
    }

    /// <summary>The spawn area a given motion type uses, for recording in a layout.</summary>
    private Transform GetActiveSpawnAreaForType(SwarmType type)
    {
        switch (type)
        {
            case SwarmType.Dispersion: return circleSpawnArea;
            case SwarmType.Densification:
            case SwarmType.DensificationV2: return densificationSpawnArea;
            case SwarmType.Flocking: return flockingSpawnArea;
            default:
                if (spawnAreas != null && selectedSpawnAreaIndex < spawnAreas.Length)
                    return spawnAreas[selectedSpawnAreaIndex];
                return null;
        }
    }

    /// <summary>Re-enables every wall in the list.</summary>
    public void EnableAllWalls()
    {
        if (walls == null) return;

        foreach (Transform wall in walls)
        {
            if (wall != null) wall.gameObject.SetActive(true);
        }
    }

    /// <summary>
    /// Enables every wall, then disables the ones whose names match the supplied list
    /// (case-insensitive, surrounding whitespace ignored). Recording rules can also match
    /// numbered copies such as Wall4 (1). Returns the names actually disabled.
    /// </summary>
    public List<string> ApplyWallsDisabledByName(List<string> wallNamesToDisable, bool includeNumberedCopies = false)
    {
        EnableAllWalls();

        List<string> disabledWalls = new List<string>();
        if (wallNamesToDisable == null || wallNamesToDisable.Count == 0) return disabledWalls;

        foreach (string rawName in wallNamesToDisable)
        {
            if (string.IsNullOrWhiteSpace(rawName)) continue;

            string targetName = rawName.Trim();
            bool matched = false;

            if (walls != null)
            {
                foreach (Transform wall in walls)
                {
                    if (wall == null) continue;

                    string wallName = wall.name;
                    bool exactMatch = string.Equals(wallName, targetName, System.StringComparison.OrdinalIgnoreCase);
                    bool copyMatch = includeNumberedCopies && !exactMatch && string.Equals(
                        Regex.Replace(wallName, @" \([0-9]+\)$", ""), targetName, System.StringComparison.OrdinalIgnoreCase);
                    if (!exactMatch && !copyMatch) continue;

                    matched = true;
                    if (!wall.gameObject.activeSelf) continue;
                    wall.gameObject.SetActive(false);
                    disabledWalls.Add(wallName);
                }
            }

            if (!matched)
            {
                Debug.LogWarning($"UI: No wall named '{targetName}' in the walls list — check the spelling or add it to the Wall Setup list.");
            }
        }

        return disabledWalls;
    }

    void Update()
    {
        if (Keyboard.current == null) return;

        // While the replay player has the scene, X and Space belong to it.
        if (IsReplayActive) return;

        if (Keyboard.current.xKey.wasPressedThisFrame)
        {
            showUI = !showUI;
        }

        if (Keyboard.current.oKey.wasPressedThisFrame)
            directionsPanel.Visible = !directionsPanel.Visible;

        if (Keyboard.current.spaceKey.wasPressedThisFrame)
        {
            ToggleMotion();
        }
    }

    /// <summary>True while the replay player is driving the scene.</summary>
    private bool IsReplayActive
    {
        get
        {
            if (replayPlayer == null) replayPlayer = GetComponent<SwarmTrajectoryPlayer>();
            return replayPlayer != null && replayPlayer.IsReplaying;
        }
    }

    private SwarmTrajectoryPlayer replayPlayer;

    void ApplyPreset(SwarmType type)
    {
        uiFriction = 0.5f;
        uiOverlapAvoid = 10.0f;
        uiSafetyDist = 0.36f;
        switch (type)
        {
            case SwarmType.Flocking:
                uiCohesion = 2.0f;
                uiSeparation = 1f;
                uiAlignment = 4.0f;
                uiRandomMvmt = 0.0f;
                uiPerceptionRad = 1.7f;
                break;
            case SwarmType.Densification:
                uiCohesion = 5.0f;
                uiSeparation = 1.0f;
                uiAlignment = 2.0f;
                uiRandomMvmt = 0.0f;
                uiPerceptionRad = 1.7f;
                break;
            case SwarmType.DensificationV2:
                uiCohesion = 6.0f;
                uiSeparation = 0.35f;
                uiAlignment = 0.0f;
                uiRandomMvmt = 0.0f;
                uiPerceptionRad = 1.5f;
                break;
            case SwarmType.Random:
                uiCohesion = 0.0f;
                uiSeparation = 0.0f;
                uiAlignment = 0.0f;
                uiRandomMvmt = 20.0f;
                uiPerceptionRad = 3.2f;
                break;
            case SwarmType.Dispersion:
                uiCohesion = 0.0f;
                uiSeparation = 5.0f;
                uiAlignment = 0.0f;
                uiRandomMvmt = 0.0f;
                uiPerceptionRad = 2.0f;
                break;
        }
    }

    void OnGUI()
    {
        if (IsReplayActive) return;
        if (directionsPanel.Visible && swarmManager != null &&
            !(TryGetComponent(out SimRecorder recorder) && recorder.OperatorOverlayHidden))
            directionsPanel.Draw(swarmManager);
        if (!showUI) return;

        if (bgTexture == null)
        {
            bgTexture = new Texture2D(1, 1);
            bgTexture.SetPixel(0, 0, new Color(0.9f, 0.9f, 0.9f, 0.4f)); // Light grey, transparent
            bgTexture.Apply();
        }

        GUIStyle bgStyle = new GUIStyle(GUI.skin.box);
        bgStyle.normal.background = bgTexture;

        // Ensure text is black via the skin rather than contentColor to prevent weird tinting
        GUI.contentColor = Color.white;
        GUI.skin.label.normal.textColor = Color.black;
        GUI.skin.toggle.normal.textColor = Color.black;
        GUI.skin.button.normal.textColor = Color.black;

        GUILayout.BeginArea(new Rect(20, 20, 550, Screen.height - 40), bgStyle);
        scrollPosition = GUILayout.BeginScrollView(scrollPosition);

        GUILayout.Label("Swarm Control UI (Press 'X' to hide)", GUI.skin.label);
        GUILayout.Space(10);

        DrawControls();

        GUILayout.EndScrollView();
        GUILayout.EndArea();
    }

    void DrawControls()
    {
        GUILayout.Label("<b>General Settings</b>");

        GUILayout.BeginHorizontal();
        GUILayout.Label("Type:", GUILayout.Width(80));
        SwarmType newType = (SwarmType)GUILayout.Toolbar((int)selectedSwarmType, System.Enum.GetNames(typeof(SwarmType)));
        if (newType != selectedSwarmType)
        {
            selectedSwarmType = newType;
            ApplyPreset(selectedSwarmType);
        }
        GUILayout.EndHorizontal();

        if (selectedSwarmType == SwarmType.DensificationV2)
        {
            GUILayout.Label("Densification V2: local neighbour attraction, no common fate.");
        }

        GUILayout.BeginHorizontal();
        GUILayout.Label("Spawn:", GUILayout.Width(80));
        AgentSpawnType newSpawnType = (AgentSpawnType)GUILayout.Toolbar((int)selectedSpawnType, System.Enum.GetNames(typeof(AgentSpawnType)));
        if (newSpawnType != selectedSpawnType)
        {
            selectedSpawnType = newSpawnType;
            ResetScene();
        }
        GUILayout.EndHorizontal();

        GUILayout.Space(10);
        GUILayout.Label("<b>Swarm Parameters</b>");

        uiNumberOfAgents = DrawSlider("Agents", uiNumberOfAgents, 4, 200, true);
        DrawSpawnCountReadout();
        uiNeighbourSpread = DrawSlider("Neighbour Spread", uiNeighbourSpread, 0.1f, 5.0f);
        uiCohesion = DrawSlider("Cohesion", uiCohesion, 0, 10);
        uiSeparation = DrawSlider("Separation", uiSeparation, 0, 10);
        uiAlignment = DrawSlider("Alignment", uiAlignment, 0, 10);
        uiFriction = DrawSlider("Friction", uiFriction, 0, 1);
        uiRandomMvmt = DrawSlider("Random Mvmt", uiRandomMvmt, 0, 100);

        GUILayout.Label("<b>Avoidance</b>");
        uiOverlapAvoid = DrawSlider("Overlap Avoid", uiOverlapAvoid, 0, 50);
        uiSafetyDist = DrawSlider("Safety Dist", uiSafetyDist, 0.1f, 5f, numberFormat: "F2");

        GUILayout.Label("<b>Perception</b>");
        uiPerceptionRad = DrawSlider("View Radius", uiPerceptionRad, 0.1f, 30f);
        uiMaxSpeed = DrawSlider("Max Speed", uiMaxSpeed, 1, 20);

        GUILayout.Space(10); GUILayout.Label("<b>Density End Rule</b>");
        DrawDensityControls();

        GUILayout.Space(10); GUILayout.Label("<b>Visualization</b>");
        uiShowPerceptionRadius = GUILayout.Toggle(uiShowPerceptionRadius, " Show Perception Radius");
        uiShowDensityArea = GUILayout.Toggle(uiShowDensityArea, " Show Density Area");
        // Pushed straight through so the outline also responds while motion is paused.
        if (swarmManager != null) swarmManager.showDensityArea = uiShowDensityArea;
        DrawVideoFinishedToggle();

        GUILayout.Space(10);
        if (GUILayout.Button("Apply Settings to Active Swarm"))
        {
            UpdateSwarmManager();
        }

        if (GUILayout.Button("Reset Scene"))
        {
            ResetScene();
        }

        if (GUILayout.Button(isRunning ? "Pause Motion" : "Play Motion"))
        {
            ToggleMotion();
        }

        GUILayout.Space(10);
        if (GUILayout.Button("Record"))
        {
            SimRecorder recorder = GetComponent<SimRecorder>();
            if (recorder == null) recorder = gameObject.AddComponent<SimRecorder>();

            if (recorder != null)
            {
                recorder.uiController = this;
                if (swarmManager != null) recorder.swarmManager = swarmManager;
                recorder.StartBatchRecording();
            }
        }

        if (GUILayout.Button("Record Current Settings"))
        {
            SimRecorder recorder = GetComponent<SimRecorder>();
            if (recorder == null) recorder = gameObject.AddComponent<SimRecorder>();

            if (recorder != null)
            {
                recorder.uiController = this;
                if (swarmManager != null) recorder.swarmManager = swarmManager;
                recorder.StartCurrentSettingsRecording();
            }
        }

        if (GUILayout.Button("Record Combinations"))
        {
            SimRecorder recorder = GetComponent<SimRecorder>();
            if (recorder == null) recorder = gameObject.AddComponent<SimRecorder>();

            if (recorder != null)
            {
                recorder.uiController = this;
                if (swarmManager != null) recorder.swarmManager = swarmManager;
                recorder.StartCombinationsRecording();
            }
        }

        if (GUILayout.Button("Record Light Sync"))
        {
            if (!TryGetComponent(out LightRecorder recorder)) recorder = gameObject.AddComponent<LightRecorder>();
            recorder.Record();
        }

        if (GUILayout.Button("LightSync (Test)"))
        {
            if (!TryGetComponent(out LightRecorder recorder)) recorder = gameObject.AddComponent<LightRecorder>();
            recorder.RecordTest();
        }

        if (GUILayout.Button("Batch Record Matched Start (same spawns)"))
        {
            SimRecorder recorder = GetComponent<SimRecorder>();
            if (recorder == null) recorder = gameObject.AddComponent<SimRecorder>();

            if (recorder != null)
            {
                recorder.uiController = this;
                if (swarmManager != null) recorder.swarmManager = swarmManager;
                recorder.StartMatchedStartBatchRecording();
            }
        }

        if (GUILayout.Button("Batch Record Single Parameter"))
        {
            SimRecorder recorder = GetComponent<SimRecorder>();
            if (recorder == null) recorder = gameObject.AddComponent<SimRecorder>();

            if (recorder != null)
            {
                recorder.uiController = this;
                if (swarmManager != null) recorder.swarmManager = swarmManager;
                recorder.StartSingleParameterBatchRecording();
            }
        }

        if (GUILayout.Button("Batch Record SwarmType x Parameter"))
        {
            SimRecorder recorder = GetComponent<SimRecorder>();
            if (recorder == null) recorder = gameObject.AddComponent<SimRecorder>();

            if (recorder != null)
            {
                recorder.uiController = this;
                if (swarmManager != null) recorder.swarmManager = swarmManager;
                recorder.StartSwarmTypeParameterBatchRecording();
            }
        }

        if (GUILayout.Button("Batch Record Obstacles (0th used)"))
        {
            SimRecorder recorder = GetComponent<SimRecorder>();
            if (recorder == null) recorder = gameObject.AddComponent<SimRecorder>();

            if (recorder != null)
            {
                recorder.uiController = this;
                if (swarmManager != null) recorder.swarmManager = swarmManager;
                recorder.StartObstacleBatchRecording();
            }
        }

        if (GUILayout.Button("Batch Record Obstacles x SpawnLocations"))
        {
            SimRecorder recorder = GetComponent<SimRecorder>();
            if (recorder == null) recorder = gameObject.AddComponent<SimRecorder>();

            if (recorder != null)
            {
                recorder.uiController = this;
                if (swarmManager != null) recorder.swarmManager = swarmManager;
                recorder.StartObstacleSpawnLocationBatchRecording();
            }
        }
    }

    float DrawSlider(string label, float val, float min, float max, bool isInt = false, string numberFormat = null)
    {
        GUILayout.BeginHorizontal();
        if (numberFormat == null)
            numberFormat = selectedSwarmType == SwarmType.DensificationV2 ? "F2" : "F1";
        GUILayout.Label($"{label}: {(isInt ? (int)val : val.ToString(numberFormat))}", GUILayout.Width(100));
        float result = GUILayout.HorizontalSlider(val, min, max);
        GUILayout.EndHorizontal();
        return isInt ? Mathf.Round(result) : result;
    }

    int DrawSlider(string label, int val, int min, int max, bool isInt = true)
    {
        return (int)DrawSlider(label, (float)val, (float)min, (float)max, true);
    }

    public void SetMotion(bool play)
    {
        StopDensificationTerminationDebug();
        isRunning = play;
        if (swarmManager != null)
        {
            UpdateSwarmManager();
            swarmManager.enabled = isRunning;

            // Baseline the density metric at the moment motion starts. SimRecorder re-captures it
            // after the warm-up delay so settling does not count toward the threshold.
            if (isRunning && densityMonitor != null)
            {
                densityMonitor.CaptureBaseline(swarmManager.agents);
            }

            SimRecorder recorder = GetComponent<SimRecorder>();
            if (isRunning && selectedSwarmType == SwarmType.DensificationV2 &&
                !IsReplayActive && (recorder == null || !recorder.IsRecording))
                densificationTerminationDebug = StartCoroutine(LogDensificationTermination());
        }
    }

    private IEnumerator LogDensificationTermination()
    {
        var counter = new SwarmSpatialClustering.DbscanCounter();
        SimRecorder recorder = GetComponent<SimRecorder>();
        SimRecorder.MotionTypeRecordingSettings settings = recorder != null
            ? recorder.GetSettingsFor(SwarmType.DensificationV2)
            : SimRecorder.CreateDensificationV2RecordingSettings();
        counter.CaptureSettings(settings.dbscanUseAutoEps, settings.dbscanEps,
            settings.dbscanMinPoints, settings.dbscanAutoEpsK, settings.dbscanSpacingMultiple);
        int count = counter.Measure(swarmManager.agents);
        if (counter.AgentCount == 0)
        {
            Debug.LogWarning("[DensificationV2] Termination check needs spawned agents.", this);
            densificationTerminationDebug = null;
            yield break;
        }

        var detector = new ClusterCountStabilityDetector();
        detector.Reset(count);
        float elapsed = 0f;
        Debug.Log($"[DensificationV2] Termination check started at t=0.00s: DBSCAN clusters={count}, " +
                  $"noise={counter.Result.NoiseCount}, radius={counter.Radius:F3} " +
                  $"({(counter.AutoRadius ? "auto" : "fixed")}), Min Points={counter.MinPoints}. " +
                  "Requires an unchanged count for 3s and at least 5s of motion.", this);

        while (true)
        {
            yield return new WaitForEndOfFrame();
            if (!isRunning || selectedSwarmType != SwarmType.DensificationV2 ||
                swarmManager == null || !swarmManager.isActiveAndEnabled || IsReplayActive) break;
            elapsed += Time.deltaTime;
            int previousCount = detector.ClusterCount;
            count = counter.Measure(swarmManager.agents);
            bool conditionMet = detector.Push(elapsed, counter.AgentCount > 0 ? count : -1);
            if (count != previousCount)
                Debug.Log($"[DensificationV2] t={elapsed:F2}s: DBSCAN cluster count " +
                          $"{previousCount} -> {count}; restarting the 3s stability window.", this);

            if (!conditionMet) continue;
            Debug.Log($"[DensificationV2] Termination condition met at t={elapsed:F2}s: " +
                      $"DBSCAN clusters={count}, noise={counter.Result.NoiseCount}, " +
                      $"count unchanged for {detector.StableFor:F2}s (window=3s, minimum run=5s). " +
                      "Play Motion continues for inspection.", this);
            break;
        }

        densificationTerminationDebug = null;
    }

    private void StopDensificationTerminationDebug()
    {
        if (densificationTerminationDebug == null) return;
        StopCoroutine(densificationTerminationDebug);
        densificationTerminationDebug = null;
    }

    private void OnDisable()
    {
        StopDensificationTerminationDebug();
    }

    /// <summary>
    /// Shows how many agents were actually placed against how many were asked for, flagged in red
    /// when the spawn routine came up short.
    /// </summary>
    private void DrawSpawnCountReadout()
    {
        int spawned = SpawnedAgentCount;

        GUIStyle style = new GUIStyle(GUI.skin.label) { richText = true };
        if (AgentSpawnShortfall)
        {
            style.normal.textColor = new Color(0.65f, 0.1f, 0.1f);
            GUILayout.Label($"<b>Spawned {spawned} / {uiNumberOfAgents}</b>  ({uiNumberOfAgents - spawned} short)", style);
            GUILayout.Label("Spawn area too small, safety distance too large, or obstacle clearance blocking.", style);
        }
        else
        {
            GUILayout.Label($"Spawned {spawned} / {uiNumberOfAgents}", style);
        }
    }

    /// <summary>
    /// Toggle for the black "Video Finished" card the recorder appends to every clip. Reads and
    /// writes the recorder's own field so the panel and the Inspector never disagree.
    /// </summary>
    private void DrawVideoFinishedToggle()
    {
        SimRecorder recorder = GetComponent<SimRecorder>();
        if (recorder == null)
        {
            GUILayout.Label(" (no SimRecorder for the Video Finished card)");
            return;
        }

        bool showOverlay = GUILayout.Toggle(recorder.showVideoFinishedOverlay, $" Show \"{recorder.videoFinishedText}\" Overlay");
        if (showOverlay != recorder.showVideoFinishedOverlay)
        {
            recorder.showVideoFinishedOverlay = showOverlay;
        }

        if (showOverlay)
        {
            recorder.videoFinishedOverlayDuration = DrawSlider("Overlay Secs", recorder.videoFinishedOverlayDuration, 0.5f, 5f);
        }
    }

    /// <summary>
    /// Metric selector, threshold slider and live readout for the density end rule. Visible in the
    /// play mode panel so the rule can be tuned without starting a recording.
    /// </summary>
    private void DrawDensityControls()
    {
        if (densityMonitor == null)
        {
            GUILayout.Label("No density monitor assigned.");
            return;
        }

        GUILayout.BeginHorizontal();
        GUILayout.Label("Metric", GUILayout.Width(110));
        SwarmDensityMetric newMetric = (SwarmDensityMetric)GUILayout.Toolbar(
            (int)densityMonitor.metric,
            new string[] { "Trimmed Hull", "Mean KNN" });
        GUILayout.EndHorizontal();

        if (newMetric != densityMonitor.metric)
        {
            densityMonitor.metric = newMetric;
            // Rebaseline: the two metrics are on different scales.
            if (isRunning) densityMonitor.CaptureBaseline(swarmManager != null ? swarmManager.agents : null);
        }

        densityTargetRatio = DrawSlider("Target Ratio", densityTargetRatio, 0.05f, 3f);

        if (showDensityReadout)
        {
            // Shown whether or not motion is running: while paused the monitor samples itself, so
            // the hull area and mean degree of the current arrangement stay visible.
            GUILayout.Label(densityMonitor.Describe(densityTargetRatio));
            GUILayout.Label(densityMonitor.DescribeConnectivity());
            GUILayout.Label(DescribeClusters());
        }

        if (GUILayout.Button("Rebaseline Density"))
        {
            densityMonitor.CaptureBaseline(swarmManager != null ? swarmManager.agents : null);
        }
    }

    // Reused so the readout, which is rebuilt every OnGUI pass, allocates nothing.
    private readonly List<int> clusterSizeBuffer = new List<int>();

    /// <summary>
    /// Live grouping readout, e.g. "Groups: 3 groups: 21, 17, 2  (largest holds 52%)".
    ///
    /// Groups are the connected components of the perception graph, the definition Hénard et al.
    /// use for fragmentation. Sampled on demand rather than cached, so it stays correct while the
    /// simulation is paused and agents are being dragged around.
    /// </summary>
    private string DescribeClusters()
    {
        if (swarmManager == null || swarmManager.agents == null) return "Groups: no agents";

        SwarmClusterMetrics.ClusterSizes(swarmManager.agents, swarmManager.perceptionRadius,
                                         clusterSizeBuffer, swarmManager.AgentColliders,
                                         true);

        if (clusterSizeBuffer.Count == 0) return "Groups: no agents";

        string summary = SwarmClusterMetrics.Describe(clusterSizeBuffer);
        if (clusterSizeBuffer.Count == 1) return $"Groups: {summary}  (intact)";

        float share = SwarmClusterMetrics.LargestFraction(clusterSizeBuffer);
        int realGroups = SwarmClusterMetrics.CountAtLeast(clusterSizeBuffer, 2);
        int strays = clusterSizeBuffer.Count - realGroups;

        return $"Groups: {summary}  (largest holds {share:P0}" +
               (strays > 0 ? $", {strays} lone agent{(strays == 1 ? "" : "s")})" : ")");
    }

    public void SetSwarmType(SwarmType type)
    {
        selectedSwarmType = type;
        ApplyPreset(selectedSwarmType);
    }

    /// <summary>The motion type currently selected in the scene.</summary>
    public SwarmType SelectedSwarmType => selectedSwarmType;

    /// <summary>How many agents were asked for.</summary>
    public int RequestedAgentCount => uiNumberOfAgents;

    internal void SetRequestedAgentCount(int count) => uiNumberOfAgents = count;

    /// <summary>How many agents the spawn routine actually managed to place.</summary>
    public int SpawnedAgentCount => activeAgents != null ? activeAgents.Count : 0;

    /// <summary>True when the last reset produced fewer agents than requested.</summary>
    public bool AgentSpawnShortfall => SpawnedAgentCount < RequestedAgentCount;

    public void SetParameter(SwarmParameterToRecord param, float value)
    {
        switch (param)
        {
            case SwarmParameterToRecord.Cohesion: uiCohesion = value; break;
            case SwarmParameterToRecord.Separation: uiSeparation = value; break;
            case SwarmParameterToRecord.Alignment: uiAlignment = value; break;
            case SwarmParameterToRecord.Friction: uiFriction = value; break;
            case SwarmParameterToRecord.RandomMovement: uiRandomMvmt = value; break;
            case SwarmParameterToRecord.OverlapAvoidance: uiOverlapAvoid = value; break;
            case SwarmParameterToRecord.SafetyDistance: uiSafetyDist = value; break;
            case SwarmParameterToRecord.PerceptionRad: uiPerceptionRad = value; break;
            case SwarmParameterToRecord.MaxSpeed: uiMaxSpeed = value; break;
        }
    }

    void ToggleMotion()
    {
        SetMotion(!isRunning);
    }

    void UpdateSwarmManager()
    {
        if (swarmManager == null) return;

        swarmManager.useDensificationV2 = selectedSwarmType == SwarmType.DensificationV2;
        swarmManager.cohesionIntensity = uiCohesion;
        swarmManager.separationIntensity = uiSeparation;
        swarmManager.alignmentIntensity = uiAlignment;
        swarmManager.frictionIntensity = uiFriction;
        swarmManager.randomMovementIntensity = uiRandomMvmt;

        swarmManager.overlappingAvoidanceIntensity = uiOverlapAvoid;
        swarmManager.safetyDistance = uiSafetyDist;
        swarmManager.envObstacleAvoidanceIntensity = 0f;

        swarmManager.perceptionRadius = uiPerceptionRad;
        swarmManager.obstacleAvoidanceRadius = 0f;
        swarmManager.maxSpeed = uiMaxSpeed;

        swarmManager.showPerceptionRadius = uiShowPerceptionRadius;
        swarmManager.showDensityArea = uiShowDensityArea;

        Transform defaultObstacle = GetDefaultObstacle();
        if (defaultObstacle != null)
        {
            SyncDefaultObstacleActiveState();

            swarmManager.centralObstacle = defaultObstacle;
        }
        else
        {
            if (obstacles != null)
            {
                for (int i = 0; i < obstacles.Count; i++)
                {
                    if (obstacles[i] != null) obstacles[i].gameObject.SetActive(false);
                }
            }
            swarmManager.centralObstacle = null;
        }

        // Common fate handling (kept as-is; only obstacle is unified).
        if (densificationCommonFate != null)
        {
            densificationCommonFate.gameObject.SetActive(selectedSwarmType == SwarmType.Densification);
            if (selectedSwarmType == SwarmType.Densification)
            {
                swarmManager.commonFateTarget = densificationCommonFate;
                swarmManager.commonFateCollider = densificationCommonFate.GetComponent<Collider2D>();
            }
        }

        if (flockingCommonFate != null)
        {
            flockingCommonFate.gameObject.SetActive(selectedSwarmType == SwarmType.Flocking);
            if (selectedSwarmType == SwarmType.Flocking)
            {
                swarmManager.commonFateTarget = flockingCommonFate;
                swarmManager.commonFateCollider = flockingCommonFate.GetComponent<Collider2D>();
            }
        }

        if (selectedSwarmType == SwarmType.Dispersion || selectedSwarmType == SwarmType.DensificationV2)
        {
            swarmManager.commonFateTarget = null;
            swarmManager.commonFateCollider = null;
        }
        else if (selectedSwarmType != SwarmType.Densification && selectedSwarmType != SwarmType.Flocking)
        {
            if (commonFates != null && commonFates.Length > 0 && selectedCommonFateIndex < commonFates.Length)
            {
                swarmManager.commonFateTarget = commonFates[selectedCommonFateIndex];
                swarmManager.commonFateCollider = swarmManager.commonFateTarget != null
                    ? swarmManager.commonFateTarget.GetComponent<Collider2D>()
                    : null;
            }
            else
            {
                swarmManager.commonFateTarget = null;
                swarmManager.commonFateCollider = null;
            }
        }

        // Ensure only the relevant common fate is visible.
        if (commonFates != null)
        {
            for (int i = 0; i < commonFates.Length; i++)
            {
                if (commonFates[i] == null) continue;
                bool shouldShow = (selectedSwarmType != SwarmType.Densification && selectedSwarmType != SwarmType.Flocking)
                    && i == selectedCommonFateIndex
                    && swarmManager.commonFateTarget == commonFates[i];
                commonFates[i].gameObject.SetActive(shouldShow);
            }
        }

        ApplyGoalAreaForType();
    }

    /// <summary>
    /// Returns the goal area Transform configured for the given swarm type (may be null).
    /// </summary>
    public Transform GetGoalAreaTransformForType(SwarmType type)
    {
        switch (type)
        {
            case SwarmType.Flocking: return flockingGoalArea;
            case SwarmType.Densification: return densificationGoalArea;
            case SwarmType.Random: return randomGoalArea;
            case SwarmType.Dispersion: return dispersionGoalArea;
        }
        return null;
    }

    /// <summary>The GoalArea component in use for the current swarm type (null if none configured).</summary>
    public GoalArea ActiveGoalArea { get; private set; }

    /// <summary>Name of the active goal area, or null when none is configured.</summary>
    public string ActiveGoalAreaName => ActiveGoalArea != null ? ActiveGoalArea.name : null;

    /// <summary>
    /// Activates only the goal area belonging to the selected swarm type, ensures it carries a
    /// GoalArea component, and hands it to the SwarmManager for per-frame counting.
    /// </summary>
    private void ApplyGoalAreaForType()
    {
        Transform activeGoalAreaTransform = GetGoalAreaTransformForType(selectedSwarmType);

        if (hideInactiveGoalAreas)
        {
            Transform[] allGoalAreas = { flockingGoalArea, densificationGoalArea, randomGoalArea, dispersionGoalArea };
            foreach (Transform area in allGoalAreas)
            {
                if (area == null) continue;
                area.gameObject.SetActive(area == activeGoalAreaTransform);
            }
        }
        else if (activeGoalAreaTransform != null)
        {
            activeGoalAreaTransform.gameObject.SetActive(true);
        }

        if (densityMonitor != null) densityMonitor.contextLabel = selectedSwarmType.ToString();

        if (activeGoalAreaTransform == null)
        {
            ActiveGoalArea = null;
            if (swarmManager != null) swarmManager.goalArea = null;
            return;
        }

        GoalArea goalArea = activeGoalAreaTransform.GetComponent<GoalArea>();
        if (goalArea == null)
        {
            goalArea = activeGoalAreaTransform.gameObject.AddComponent<GoalArea>();
        }

        // Tag logs with the motion type so console output is readable during batch runs.
        goalArea.contextLabel = selectedSwarmType.ToString();

        ActiveGoalArea = goalArea;
        if (swarmManager != null) swarmManager.goalArea = goalArea;
    }

    public void ResetScene()
    {
        StopDensificationTerminationDebug();
        isRunning = false;
        if (swarmManager != null)
            swarmManager.enabled = false;

        SyncDefaultObstacleActiveState();
        PlaceDefaultObstacleAtDefaultSpawnLocation();

        // Start every run with all walls present; recording rules disable per motion type afterwards.
        EnableAllWalls();

        foreach (var agent in activeAgents)
        {
            if (agent != null) Destroy(agent);
        }
        activeAgents.Clear();

        Transform activeSpawnArea = ActivateSelectedSpawnArea();

        if (agentPrefab == null || activeSpawnArea == null)
        {
            Debug.LogWarning("UI: Missing agent prefab or active spawn area!");
            return;
        }

        SpawnAgentsInArea(activeSpawnArea);
    }

    internal Transform ActivateSelectedSpawnArea()
    {
        Transform activeSpawnArea = null;

        if (selectedSwarmType == SwarmType.Dispersion || selectedSwarmType == SwarmType.Densification ||
            selectedSwarmType == SwarmType.DensificationV2 || selectedSwarmType == SwarmType.Flocking)
        {
            if (selectedSwarmType == SwarmType.Dispersion)
            {
                activeSpawnArea = circleSpawnArea;
                if (circleSpawnArea != null) circleSpawnArea.gameObject.SetActive(true);
                if (densificationSpawnArea != null) densificationSpawnArea.gameObject.SetActive(false);
                if (flockingSpawnArea != null) flockingSpawnArea.gameObject.SetActive(false);
            }
            else if (selectedSwarmType == SwarmType.Densification || selectedSwarmType == SwarmType.DensificationV2)
            {
                activeSpawnArea = densificationSpawnArea;
                if (densificationSpawnArea != null) densificationSpawnArea.gameObject.SetActive(true);
                if (circleSpawnArea != null) circleSpawnArea.gameObject.SetActive(false);
                if (flockingSpawnArea != null) flockingSpawnArea.gameObject.SetActive(false);
            }
            else
            {
                activeSpawnArea = flockingSpawnArea;
                if (flockingSpawnArea != null) flockingSpawnArea.gameObject.SetActive(true);
                if (circleSpawnArea != null) circleSpawnArea.gameObject.SetActive(false);
                if (densificationSpawnArea != null) densificationSpawnArea.gameObject.SetActive(false);
            }

            // disable other spawn areas
            if (spawnAreas != null)
            {
                foreach (var area in spawnAreas)
                {
                    if (area != null) area.gameObject.SetActive(false);
                }
            }
        }
        else
        {
            if (circleSpawnArea != null) circleSpawnArea.gameObject.SetActive(false);
            if (densificationSpawnArea != null) densificationSpawnArea.gameObject.SetActive(false);
            if (flockingSpawnArea != null) flockingSpawnArea.gameObject.SetActive(false);

            if (spawnAreas != null && spawnAreas.Length > 0)
            {
                // enable only the selected standard spawn area
                for (int i = 0; i < spawnAreas.Length; i++)
                {
                    if (spawnAreas[i] != null) spawnAreas[i].gameObject.SetActive(i == selectedSpawnAreaIndex);
                }

                if (selectedSpawnAreaIndex < spawnAreas.Length)
                {
                    activeSpawnArea = spawnAreas[selectedSpawnAreaIndex];
                }
            }
        }

        return activeSpawnArea;
    }

    private void SpawnAgentsInArea(Transform activeSpawnArea)
    {
        Vector3 center = activeSpawnArea.position;

        Transform activeObstacle = GetDefaultObstacle();
        float obstacleSpawnPadding = AgentObstacleClearance();

        if (selectedSpawnType == AgentSpawnType.Spiral)
        {
            // Spawn evenly spaced in a filled circle using Fermat's spiral
            float radius = Mathf.Max(activeSpawnArea.lossyScale.x, activeSpawnArea.lossyScale.y) / 2f;
            float goldenAngle = 137.5f * Mathf.Deg2Rad;

            int spawned = 0;
            int i = 0;
            while (spawned < uiNumberOfAgents && i < 10000) // 10000 limit to prevent infinite loops
            {
                // Calculate distance from center to evenly distribute points area wise
                float r = radius * Mathf.Sqrt((float)i / Mathf.Max(1, uiNumberOfAgents - 1));
                float theta = i * goldenAngle;

                float posX = center.x + r * Mathf.Cos(theta);
                float posY = center.y + r * Mathf.Sin(theta);
                Vector3 spawnPos = new Vector3(posX, posY, center.z);

                bool valid = true;
                if (IsTooCloseToObstacle(spawnPos, activeObstacle, obstacleSpawnPadding)) valid = false;

                if (valid)
                {
                    GameObject newAgent = Instantiate(agentPrefab, spawnPos, Quaternion.identity);
                    activeAgents.Add(newAgent);
                    spawned++;
                }
                i++;
            }
        }
        else if (selectedSpawnType == AgentSpawnType.Random)
        {
            // Random spawn
            Vector3 size = activeSpawnArea.lossyScale;
            Vector3 min = center - size / 2f;
            Vector3 max = center + size / 2f;

            int spawned = 0;
            int attempts = 0;

            while (spawned < uiNumberOfAgents && attempts < 10000)
            {
                float posX = Random.Range(min.x, max.x);
                float posY = Random.Range(min.y, max.y);
                Vector3 spawnPos = new Vector3(posX, posY, center.z);

                bool valid = true;
                if (IsTooCloseToObstacle(spawnPos, activeObstacle, obstacleSpawnPadding)) valid = false;

                if (valid)
                {
                    foreach (GameObject agent in activeAgents)
                    {
                        if (Vector3.Distance(agent.transform.position, spawnPos) < uiSafetyDist)
                        {
                            valid = false;
                            break;
                        }
                    }
                }

                if (valid)
                {
                    GameObject newAgent = Instantiate(agentPrefab, spawnPos, Quaternion.identity);
                    activeAgents.Add(newAgent);
                    spawned++;
                }
                attempts++;
            }
        }
        else if (selectedSpawnType == AgentSpawnType.Chain)
        {
            // Chain spawn
            Vector3 size = activeSpawnArea.lossyScale;
            Vector3 min = center - size / 2f;
            Vector3 max = center + size / 2f;
            int spawned = 0;
            int attempts = 0;
            int chainRestarts = 0;

            while (spawned < uiNumberOfAgents && chainRestarts < 100)
            {
                Vector3 spawnPos = Vector3.zero;
                bool valid = true;
                bool insertAtStart = false;

                if (spawned == 0)
                {
                    spawnPos = new Vector3(Random.Range(min.x, max.x), Random.Range(min.y, max.y), center.z);
                    if (IsTooCloseToObstacle(spawnPos, activeObstacle, obstacleSpawnPadding)) valid = false;
                }
                else
                {
                    insertAtStart = (attempts >= 50); // After some failures on one end, start growing out from the FIRST agent
                    int targetIndex = insertAtStart ? 0 : activeAgents.Count - 1;
                    GameObject targetAgent = activeAgents[targetIndex];

                    float angle = Random.Range(0f, Mathf.PI * 2f);
                    float dist = Random.Range(uiSafetyDist, uiPerceptionRad);
                    spawnPos = targetAgent.transform.position + new Vector3(Mathf.Cos(angle) * dist, Mathf.Sin(angle) * dist, 0);

                    if (spawnPos.x < min.x || spawnPos.x > max.x || spawnPos.y < min.y || spawnPos.y > max.y)
                    {
                        valid = false;
                    }
                    else if (IsTooCloseToObstacle(spawnPos, activeObstacle, obstacleSpawnPadding))
                    {
                        valid = false;
                    }
                    else
                    {
                        for (int i = 0; i < activeAgents.Count; i++)
                        {
                            float d = Vector3.Distance(activeAgents[i].transform.position, spawnPos);
                            if (i == targetIndex)
                            {
                                if (d < uiSafetyDist) { valid = false; break; }
                            }
                            else
                            {
                                if (d <= uiPerceptionRad) { valid = false; break; }
                            }
                        }
                    }
                }

                if (valid)
                {
                    GameObject newAgent = Instantiate(agentPrefab, spawnPos, Quaternion.identity);
                    if (insertAtStart && spawned > 0)
                    {
                        activeAgents.Insert(0, newAgent); // Prepend it so it remains a single chain
                    }
                    else
                    {
                        activeAgents.Add(newAgent);
                    }

                    spawned++;
                    attempts = 0; // Reset attempts for the next agent
                }
                else
                {
                    attempts++;
                    // If we get totally stuck on both ends for a while, scrap the chain and start over
                    if (attempts > 150)
                    {
                        foreach (var a in activeAgents) Destroy(a);
                        activeAgents.Clear();
                        spawned = 0;
                        attempts = 0;
                        chainRestarts++;
                    }
                }
            }
        }
        else
        {
            // Grid spawn
            Vector3 size = activeSpawnArea.lossyScale;
            Vector3 min = center - size / 2f;

            int sideLength = Mathf.CeilToInt(Mathf.Sqrt(uiNumberOfAgents));
            float stepX = sideLength > 1 ? size.x / (sideLength - 1) : 0;
            float stepY = sideLength > 1 ? size.y / (sideLength - 1) : 0;

            int count = 0;
            int attempts = 0;

            // Adjust grid size to potentially find enough valid spots
            int searchSide = sideLength;
            while (count < uiNumberOfAgents && attempts < 100)
            {
                for (int x = 0; x < searchSide; x++)
                {
                    for (int y = 0; y < searchSide; y++)
                    {
                        if (count >= uiNumberOfAgents) break;

                        float posX = searchSide == 1 ? center.x : min.x + (x * stepX);
                        float posY = searchSide == 1 ? center.y : min.y + (y * stepY);
                        Vector3 spawnPos = new Vector3(posX, posY, center.z);

                        bool valid = true;
                        if (IsTooCloseToObstacle(spawnPos, activeObstacle, obstacleSpawnPadding)) valid = false;

                        if (valid)
                        {
                            // we need to make sure we don't spawn in the same place multiple times
                            if (attempts == 0 || activeAgents.Find(a => Vector3.Distance(a.transform.position, spawnPos) < 0.1f) == null)
                            {
                                GameObject newAgent = Instantiate(agentPrefab, spawnPos, Quaternion.identity);
                                activeAgents.Add(newAgent);
                                count++;
                            }
                        }
                    }
                }
                searchSide++;
                stepX = searchSide > 1 ? size.x / (searchSide - 1) : 0;
                stepY = searchSide > 1 ? size.y / (searchSide - 1) : 0;
                attempts++;
            }
        }

        // Every spawn routine gives up after a capped number of attempts, so it can quietly
        // produce fewer agents than asked for; FinaliseSpawn reports that.
        FinaliseSpawn($"{selectedSpawnType} placement");
    }

    void OnDrawGizmos()
    {
        Gizmos.color = Color.blue;

        Transform defaultObstacle = GetDefaultObstacle();
        if (defaultObstacle != null) DrawObstacleGizmos(defaultObstacle, 0f);
    }

    private float AgentObstacleClearance()
    {
        CircleCollider2D circle = agentPrefab.GetComponent<CircleCollider2D>();
        if (circle == null) return 0f;
        Vector3 scale = circle.transform.lossyScale;
        return circle.radius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y)) +
            ((Vector2)circle.transform.TransformVector(circle.offset)).magnitude + 0.001f;
    }

    private bool IsTooCloseToObstacle(Vector3 point, Transform obstacleTransform, float padding)
    {
        if (obstacleTransform == null) return false;
        padding = Mathf.Max(0f, padding);

        // Prefer colliders (shape-aware).
        Collider2D collider2D = obstacleTransform.GetComponent<Collider2D>();
        if (collider2D != null)
        {
            Vector2 p2 = new Vector2(point.x, point.y);
            if (collider2D.OverlapPoint(p2)) return true;
            Vector2 closest = collider2D.ClosestPoint(p2);
            float dist = Vector2.Distance(p2, closest);
            return dist < padding;
        }

        Collider collider3D = obstacleTransform.GetComponent<Collider>();
        if (collider3D != null)
        {
            if (collider3D.bounds.Contains(point))
            {
                // Fast-path; not perfect for concave meshes but fine for typical primitives.
                // ClosestPoint will still be used for the distance check.
            }
            Vector3 closest = collider3D.ClosestPoint(point);
            float dist = Vector3.Distance(point, closest);
            if (dist == 0f) return true;
            return dist < padding;
        }

        // Fallback: approximate by distance to transform position.
        return Vector3.Distance(point, obstacleTransform.position) < padding;
    }

    private void DrawObstacleGizmos(Transform obstacleTransform, float padding)
    {
        if (obstacleTransform == null) return;

        // 2D colliders
        Collider2D collider2D = obstacleTransform.GetComponent<Collider2D>();
        if (collider2D != null)
        {
            DrawCollider2DGizmos(collider2D, Mathf.Max(0f, padding));
            return;
        }

        // 3D colliders
        Collider collider3D = obstacleTransform.GetComponent<Collider>();
        if (collider3D != null)
        {
            DrawCollider3DGizmos(collider3D, Mathf.Max(0f, padding));
            return;
        }

        // Fallback
        Gizmos.DrawWireSphere(obstacleTransform.position, Mathf.Max(0f, padding));
    }

    private void DrawCollider2DGizmos(Collider2D col, float padding)
    {
        if (col is CircleCollider2D circle)
        {
            Vector3 center = circle.transform.TransformPoint(circle.offset);
            float scale = Mathf.Max(Mathf.Abs(circle.transform.lossyScale.x), Mathf.Abs(circle.transform.lossyScale.y));
            float radius = circle.radius * scale + padding;
            Gizmos.DrawWireSphere(center, radius);
            return;
        }

        if (col is BoxCollider2D box)
        {
            Vector3 center = box.transform.TransformPoint(box.offset);
            Vector3 lossy = box.transform.lossyScale;
            Vector2 sizeWorld = new Vector2(box.size.x * Mathf.Abs(lossy.x), box.size.y * Mathf.Abs(lossy.y));
            Vector3 size = new Vector3(sizeWorld.x + 2f * padding, sizeWorld.y + 2f * padding, 0.01f);

            Matrix4x4 old = Gizmos.matrix;
            Gizmos.matrix = Matrix4x4.TRS(center, box.transform.rotation, Vector3.one);
            Gizmos.DrawWireCube(Vector3.zero, size);
            Gizmos.matrix = old;
            return;
        }

        if (col is CapsuleCollider2D capsule)
        {
            // Approximate capsule by drawing an expanded bounds box.
            Bounds b = capsule.bounds;
            Vector3 size = b.size + new Vector3(2f * padding, 2f * padding, 0.01f);
            Gizmos.DrawWireCube(b.center, size);
            return;
        }

        if (col is PolygonCollider2D poly)
        {
            // Draw the polygon outline.
            for (int p = 0; p < poly.pathCount; p++)
            {
                Vector2[] path = poly.GetPath(p);
                if (path == null || path.Length < 2) continue;

                for (int i = 0; i < path.Length; i++)
                {
                    Vector3 a = poly.transform.TransformPoint(path[i]);
                    Vector3 b = poly.transform.TransformPoint(path[(i + 1) % path.Length]);
                    Gizmos.DrawLine(a, b);
                }
            }

            // Padding visualization: expanded bounds.
            if (padding > 0f)
            {
                Bounds b = poly.bounds;
                Gizmos.DrawWireCube(b.center, b.size + new Vector3(2f * padding, 2f * padding, 0.01f));
            }
            return;
        }

        if (col is EdgeCollider2D edge)
        {
            Vector2[] pts = edge.points;
            if (pts != null && pts.Length >= 2)
            {
                for (int i = 0; i < pts.Length - 1; i++)
                {
                    Vector3 a = edge.transform.TransformPoint(pts[i] + edge.offset);
                    Vector3 b = edge.transform.TransformPoint(pts[i + 1] + edge.offset);
                    Gizmos.DrawLine(a, b);
                }
            }
            if (padding > 0f)
            {
                Bounds b = edge.bounds;
                Gizmos.DrawWireCube(b.center, b.size + new Vector3(2f * padding, 2f * padding, 0.01f));
            }
            return;
        }

        // Generic fallback: bounds.
        {
            Bounds b = col.bounds;
            Gizmos.DrawWireCube(b.center, b.size + new Vector3(2f * padding, 2f * padding, 0.01f));
        }
    }

    private void DrawCollider3DGizmos(Collider col, float padding)
    {
        if (col is SphereCollider sphere)
        {
            Vector3 center = sphere.transform.TransformPoint(sphere.center);
            float scale = Mathf.Max(
                Mathf.Abs(sphere.transform.lossyScale.x),
                Mathf.Abs(sphere.transform.lossyScale.y),
                Mathf.Abs(sphere.transform.lossyScale.z));
            float radius = sphere.radius * scale + padding;
            Gizmos.DrawWireSphere(center, radius);
            return;
        }

        if (col is BoxCollider box)
        {
            Vector3 center = box.transform.TransformPoint(box.center);
            Vector3 lossy = box.transform.lossyScale;
            Vector3 sizeWorld = new Vector3(
                box.size.x * Mathf.Abs(lossy.x),
                box.size.y * Mathf.Abs(lossy.y),
                box.size.z * Mathf.Abs(lossy.z));
            Vector3 size = sizeWorld + Vector3.one * (2f * padding);

            Matrix4x4 old = Gizmos.matrix;
            Gizmos.matrix = Matrix4x4.TRS(center, box.transform.rotation, Vector3.one);
            Gizmos.DrawWireCube(Vector3.zero, size);
            Gizmos.matrix = old;
            return;
        }

        if (col is CapsuleCollider capsule)
        {
            // Approximate by expanded bounds.
            Bounds b = capsule.bounds;
            Gizmos.DrawWireCube(b.center, b.size + Vector3.one * (2f * padding));
            return;
        }

        // MeshCollider or anything else: expanded bounds.
        {
            Bounds b = col.bounds;
            Gizmos.DrawWireCube(b.center, b.size + Vector3.one * (2f * padding));
        }
    }

    private Transform GetDefaultObstacle()
    {
        if (obstacles == null || obstacles.Count == 0) return null;
        return obstacles[0];
    }

    private Transform GetDefaultObstacleSpawnLocation()
    {
        if (obstacleSpawnLocations == null || obstacleSpawnLocations.Count == 0) return null;
        return obstacleSpawnLocations[0];
    }

    public void SetDefaultObstacleSpawnLocation(Transform newDefaultSpawnLocation)
    {
        if (obstacleSpawnLocations == null) obstacleSpawnLocations = new List<Transform>();

        if (newDefaultSpawnLocation == null)
        {
            if (obstacleSpawnLocations.Count > 0) obstacleSpawnLocations[0] = null;
            return;
        }

        obstacleSpawnLocations.Remove(newDefaultSpawnLocation);
        obstacleSpawnLocations.Insert(0, newDefaultSpawnLocation);

        PlaceDefaultObstacleAtDefaultSpawnLocation();
    }

    public void SetDefaultObstacle(Transform newDefaultObstacle)
    {
        if (obstacles == null) obstacles = new List<Transform>();

        if (newDefaultObstacle == null)
        {
            if (obstacles.Count > 0) obstacles[0] = null;
            return;
        }

        // Ensure the requested obstacle becomes index 0.
        obstacles.Remove(newDefaultObstacle);
        obstacles.Insert(0, newDefaultObstacle);

        SyncDefaultObstacleActiveState();
        PlaceDefaultObstacleAtDefaultSpawnLocation();
        if (swarmManager != null) swarmManager.centralObstacle = GetDefaultObstacle();
    }

    private void PlaceDefaultObstacleAtDefaultSpawnLocation()
    {
        Transform obstacle = GetDefaultObstacle();
        Transform spawn = GetDefaultObstacleSpawnLocation();
        if (obstacle == null || spawn == null) return;

        // Always move the obstacle root.
        obstacle.position = spawn.position;
        // obstacle.rotation = spawn.rotation;

        // If any rigidbodies exist on the obstacle hierarchy (common if collider is on a child),
        // sync them too so physics/colliders match the transform you see.
        Rigidbody2D rb2D = obstacle.GetComponent<Rigidbody2D>();
        if (rb2D == null) rb2D = obstacle.GetComponentInChildren<Rigidbody2D>();
        if (rb2D != null)
        {
            Vector3 p = rb2D.transform.position;
            rb2D.position = new Vector2(p.x, p.y);
            rb2D.rotation = rb2D.transform.eulerAngles.z;
            if (rb2D.bodyType != RigidbodyType2D.Static)
            {
                rb2D.linearVelocity = Vector2.zero;
                rb2D.angularVelocity = 0f;
            }
        }

        // Ensure collider bounds update immediately (avoids a one-frame mismatch).
        Physics2D.SyncTransforms();
    }

    private void SyncDefaultObstacleActiveState()
    {
        if (obstacles == null) return;

        for (int i = 0; i < obstacles.Count; i++)
        {
            if (obstacles[i] == null) continue;
            bool active = i == 0;
            obstacles[i].gameObject.SetActive(active);
            if (active)
            {
                // Non-simulated bodies hide their colliders from ClosestPoint and cast queries.
                foreach (Rigidbody2D body in obstacles[i].GetComponentsInChildren<Rigidbody2D>())
                    body.simulated = true;
            }
        }
    }
}
