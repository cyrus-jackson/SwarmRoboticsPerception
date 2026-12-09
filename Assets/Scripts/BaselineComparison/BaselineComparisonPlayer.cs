using System;
using System.IO;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;
#if UNITY_EDITOR
using System.Threading.Tasks;
#endif

/// <summary>Loads one completed comparison batch and controls every clip on a shared timeline.</summary>
[DisallowMultipleComponent]
public sealed class BaselineComparisonPlayer : MonoBehaviour
{
    [Tooltip("LightSync batch folder. Accepts an absolute path or a path relative to the project folder.")]
    [SerializeField] private string batchFolder;
    [SerializeField] private string selectedComparison;
    [SerializeField, HideInInspector] private string[] selectedColumns;

    public static (string id, string label)[] ReadComparisonOptions(string folder)
    {
        var catalog = BaselineLightSyncCatalog.Load(BaselineComparisonBatch.ResolvePath(folder));
        return catalog.comparisons.ConvertAll(comparison => (comparison.Id, comparison.Label)).ToArray();
    }

    public bool ApplySelection() => PlayComparison(batchFolder);

#if UNITY_EDITOR
    private const string GridLayoutVersion = "v2";
    private TaskCompletionSource<(string path, bool alreadyRecorded)> gridRecording;
    private FlockGridCapture gridCapture;
    private string gridRecordingPath;
    private bool recordingAll;

    public async Task<(int saved, int existing)> RecordAllGrids(Action<int, int> reportProgress)
    {
        if (recordingAll || gridRecording != null) throw new InvalidOperationException("A comparison export is already running.");
        string path = BaselineComparisonBatch.ResolvePath(batchFolder);
        var catalog = BaselineLightSyncCatalog.IsBatchFolder(path) ? BaselineLightSyncCatalog.Load(path) : null;
        var comparisons = catalog != null
            ? catalog.comparisons.Select(DescribeLightSyncComparison).ToArray()
            : ReadLegacyExportSelections(path);
        int saved = 0;
        int existing = 0;
        recordingAll = true;
        try
        {
            foreach (var comparison in comparisons)
            {
                reportProgress?.Invoke(saved + existing, comparisons.Length);
                var result = await RecordComparison(comparison);
                if (result.alreadyRecorded) existing++;
                else saved++;
            }
            return (saved, existing);
        }
        finally
        {
            recordingAll = false;
            if (catalog != null && this != null && Application.isPlaying && isActiveAndEnabled) ApplySelection();
        }
    }

    public Task<(string path, bool alreadyRecorded)> RecordGridOnce()
    {
        if (recordingAll) throw new InvalidOperationException("A comparison export is already running.");
        if (gridRecording != null) return gridRecording.Task;
        string path = BaselineComparisonBatch.ResolvePath(batchFolder);
        if (BaselineLightSyncCatalog.IsBatchFolder(path)) return RecordComparison(ReadLightSyncComparison(path));

        string[] folders = ReadLegacyGridFolders(path);
        int currentGrid = gridFolders.Length > 0 ? Array.IndexOf(folders, gridFolders[gridIndex]) : -1;
        int column = currentGrid >= 0 ? legacyColumn : 0;
        string folder = folders[Math.Max(0, currentGrid)];
        var manifest = ReadLegacyManifest(folder);
        return BaselineGridRecording.Start(LegacyClipPaths(folder, column), manifest.frameRate);
    }

    private static LightSyncSelection[] ReadLegacyExportSelections(string path) => ReadLegacyGridFolders(path)
        .SelectMany(folder =>
        {
            var manifest = ReadLegacyManifest(folder);
            return Enumerable.Range(0, manifest.columns.Length).Select(column => new LightSyncSelection
            {
                files = LegacyClipPaths(folder, column),
                frameRate = manifest.frameRate,
            });
        }).ToArray();

    private Task<(string path, bool alreadyRecorded)> RecordComparison(LightSyncSelection comparison)
    {
        if (comparison.sourceBatchName == null) return BaselineGridRecording.Start(comparison.files, comparison.frameRate);

        string folder = Path.Combine("GridRecording", "LightSync", comparison.sourceBatchName);
        string fileStem = comparison.exportName == null ? "grid" : $"{comparison.exportName}_{GridLayoutVersion}";
        string output = BaselineGridRecording.OutputPath(comparison.files, folder, fileStem);
        if (comparison.repeats == null) return BaselineGridRecording.Start(comparison.files, comparison.frameRate, output);

        if (File.Exists(output)) return Task.FromResult((output, true));
        if (!Application.isPlaying || !isActiveAndEnabled)
            throw new InvalidOperationException("Enter Play Mode to record the labeled comparison grid.");

        ReleasePlayers();
        OpenLightSyncComparison(comparison);
        gridRecordingPath = output;
        gridRecording = new TaskCompletionSource<(string, bool)>(TaskCreationOptions.RunContinuationsAsynchronously);
        return gridRecording.Task;
    }
#endif

    public bool CanMoveLegacyComparison(int direction)
    {
        if (!Application.isPlaying || !isActiveAndEnabled || gridFolders.Length == 0) return false;
#if UNITY_EDITOR
        if (recordingAll || gridRecording != null) return false;
#endif
        if (direction == -1) return gridIndex > 0 || legacyColumn > 0;
        return direction == 1 && (gridIndex < gridFolders.Length - 1 || legacyColumn < legacyColumnCount - 1);
    }

    private enum State { Empty, Preparing, Seeking, Playing, Failed }

    private sealed class Cell
    {
        internal VideoPlayer player;
        internal RawImage image;
        internal AspectRatioFitter aspect;
        internal RenderTexture texture;
        internal string fileName;
        internal long lastFrame;
        internal bool atEnd;
    }

    private Cell[] cells = Array.Empty<Cell>();
    private string[] gridFolders = Array.Empty<string>();
    private int gridIndex;
    private int legacyColumn;
    private int legacyColumnCount;
    private State state;
    private BaselineComparisonBatch batch;
    private GameObject gridRoot;
    private TextMeshProUGUI gridStatus;
    private RectTransform[] layoutPanels;
    private Vector2 lastLayoutSize;
    private string loadError;
    private double operationStarted;
    private double startedAt;
    private double time;

    private const float DecoderTimeout = 30f;
    private const float HeaderHeight = 28f;
    private const float LayoutNumberHeight = 18f;
    private const float ClipLabelHeight = 26f;
    private const float LayoutGap = 6f;

    private void Start()
    {
        MigrateSelection();
        if (!string.IsNullOrWhiteSpace(batchFolder)) ApplySelection();
    }

    private void OnValidate() => MigrateSelection();

    private void MigrateSelection()
    {
        if (selectedColumns == null || selectedColumns.Length == 0) return;
        if (string.IsNullOrEmpty(selectedComparison))
            selectedComparison = Array.Find(selectedColumns, id => !string.IsNullOrEmpty(id) && id != "-");
        selectedColumns = Array.Empty<string>();
    }

    private void OnDisable()
    {
        ReleasePlayers();
        state = State.Empty;
    }

    private void Update()
    {
        UpdateRepeatLayout();
        if (loadError != null)
        {
            Fail(loadError);
            return;
        }

        double now = Time.realtimeSinceStartupAsDouble;
        switch (state)
        {
            case State.Preparing:
                if (AllPrepared())
                {
                    if (BindPreparedClips()) RewindPlayers();
                }
                else if (now - operationStarted > DecoderTimeout)
                    Fail("Timed out preparing the comparison videos.");
                break;
            case State.Seeking:
                if (AllAtStart()) StartPlayers();
                else if (now - operationStarted > DecoderTimeout)
                    Fail("Timed out rewinding the comparison videos.");
                break;
            case State.Playing:
                time = Time.captureDeltaTime > 0f ? time + Time.captureDeltaTime : now - startedAt;
                if (time >= batch.frameCount / (double)batch.frameRate)
                {
#if UNITY_EDITOR
                    CompleteGridCapture(true);
#endif
                    // Start a fresh decoder pass. Shorter clips may still be seeking to their last frame.
                    PreparePlayers(restart: true);
                    break;
                }
                foreach (Cell cell in cells) AdvanceCell(cell);
                break;
        }
    }

    public bool PlayComparison(string folder)
    {
        if (!Application.isPlaying || !isActiveAndEnabled) return false;
#if UNITY_EDITOR
        if (recordingAll || gridRecording != null) return false;
#endif

        ReleasePlayers();
        batchFolder = folder;
        gridFolders = Array.Empty<string>();
        gridIndex = 0;
        legacyColumn = 0;
        legacyColumnCount = 0;
        try
        {
            if (string.IsNullOrWhiteSpace(folder))
                throw new InvalidDataException("Choose a completed batch folder.");
            string path = BaselineComparisonBatch.ResolvePath(folder);
            if (BaselineLightSyncCatalog.IsBatchFolder(path))
                return PlayLightSyncGrid(path);
            gridFolders = ReadLegacyGridFolders(path);
            return PlayLegacyComparison();
        }
        catch (Exception exception)
        {
            Fail(exception.Message);
            return false;
        }
    }

    private bool PlayLightSyncGrid(string path)
    {
        OpenLightSyncComparison(ReadLightSyncComparison(path));
        return true;
    }

    private sealed class LightSyncSelection
    {
        internal int frameRate;
        internal string[] files;
        internal string[] labels;
        internal string title;
        internal int[] repeats;
        internal string sourceBatchName;
        internal string exportName;
    }

    private void OpenLightSyncComparison(LightSyncSelection selection) => OpenComparison(
        new BaselineComparisonBatch { frameRate = selection.frameRate }, selection.files, selection.labels,
        selection.title, selection.repeats);

    private LightSyncSelection ReadLightSyncComparison(string path)
    {
        var catalog = BaselineLightSyncCatalog.Load(path);
        var comparison = string.IsNullOrEmpty(selectedComparison)
            ? catalog.comparisons[0] : catalog.comparisons.Find(option => option.Id == selectedComparison);
        if (comparison == null) throw new InvalidDataException("Choose an available motion and parameter set in the Inspector.");
        return DescribeLightSyncComparison(comparison);
    }

    private static LightSyncSelection DescribeLightSyncComparison(BaselineLightSyncCatalog.Comparison comparison)
    {
        var first = comparison.First;
        // A comparison can contain repeats from multiple batches. Use the newest contributing batch.
        string sourceBatchName = comparison.rows.Select(row => new DirectoryInfo(row.folder).Name)
            .OrderByDescending(name => name, StringComparer.Ordinal).First();
        if (!first.HasDotVideo) return new LightSyncSelection
        {
            frameRate = first.frameRate,
            files = first.ClipPaths,
            labels = Array.ConvertAll(first.conditions, BaselineLightSyncCatalog.LabelFor),
            sourceBatchName = sourceBatchName,
        };

        return new LightSyncSelection
        {
            frameRate = first.frameRate,
            files = comparison.rows.SelectMany(row => new[] { row.DotVideo }.Concat(row.ClipPaths)).ToArray(),
            labels = first.IsFreshPair
                ? new[] { "Study 1 (original)", "Study 2 Sync Lights", "Study 2 Random Lights" }
                : new[] { "Study 1 (original)", "Study 2 No Lights", "Study 2 Sync Lights", "Study 2 Random Lights" },
            title = first.Title,
            repeats = comparison.rows.ConvertAll(row => row.Repeat).ToArray(),
            sourceBatchName = sourceBatchName,
            exportName = FormattableString.Invariant($"{first.motion.ToString().ToLowerInvariant()}_s{first.clips[0].maxSpeed:R}_p{first.clips[0].perceptionRadius:R}_n{first.clips[0].randomMovement:R}"),
        };
    }

    private static string[] ReadLegacyGridFolders(string path)
    {
        string indexPath = Path.Combine(path, BaselineCombinationIndex.FileName);
        if (!File.Exists(indexPath)) return new[] { path };

        var index = JsonUtility.FromJson<BaselineCombinationIndex>(File.ReadAllText(indexPath));
        if (index?.grids == null || index.grids.Count == 0 || index.grids.Exists(name =>
            string.IsNullOrWhiteSpace(name) || name == "." || name == ".." || name != Path.GetFileName(name)))
            throw new InvalidDataException("The selected combinations folder has an invalid grid index.");
        return index.grids.ConvertAll(name => Path.Combine(path, name)).ToArray();
    }

    private static BaselineComparisonBatch ReadLegacyManifest(string path)
    {
        var manifest = JsonUtility.FromJson<BaselineComparisonBatch>(
            File.ReadAllText(Path.Combine(path, BaselineComparisonBatch.ManifestName)));
        if (manifest == null || manifest.version != 1 || manifest.frameRate <= 0 || manifest.frameCount <= 0 ||
            manifest.width <= 0 || manifest.height <= 0 || manifest.width > SystemInfo.maxTextureSize ||
            manifest.height > SystemInfo.maxTextureSize || manifest.columns == null ||
            manifest.columns.Length < 1 || manifest.columns.Length > BaselineComparisonBatch.ColumnCount ||
            Array.Exists(manifest.columns, column => column == null))
            throw new InvalidDataException("The selected folder has an invalid comparison manifest.");
        return manifest;
    }

    private static string[] LegacyClipPaths(string folder, int column) =>
        Array.ConvertAll(BaselineComparisonBatch.Rows, row => Path.Combine(folder, BaselineComparisonBatch.ClipName(column, row)));

    private bool PlayLegacyComparison()
    {
        ReleasePlayers();
        string path = gridFolders[gridIndex];
        try
        {
            BaselineComparisonBatch manifest = ReadLegacyManifest(path);
            legacyColumnCount = manifest.columns.Length;
            if (legacyColumn < 0) legacyColumn = legacyColumnCount - 1;
            OpenComparison(manifest, LegacyClipPaths(path, legacyColumn),
                Array.ConvertAll(BaselineComparisonBatch.Rows, manifest.RowLabel));
            return true;
        }
        catch (Exception exception)
        {
            Fail(exception.Message);
            return false;
        }
    }

    private void OpenComparison(BaselineComparisonBatch manifest, string[] clipPaths, string[] labels,
        string title = null, int[] repeats = null)
    {
        CreateGrid("Preparing recordings…");
        cellsPerPanel = repeats != null ? Mathf.Clamp(labels.Length, 1, 4) : 4;
        if (repeats != null) CreateRepeatGrid(title, repeats);
        cells = new Cell[clipPaths.Length];
        for (int index = 0; index < clipPaths.Length; index++)
            CreatePlayer(index, clipPaths[index], labels[index % labels.Length]);

        batch = manifest;
        PreparePlayers(restart: false);
    }

    private void PreparePlayers(bool restart)
    {
        state = State.Preparing;
        operationStarted = Time.realtimeSinceStartupAsDouble;
        foreach (Cell cell in cells)
        {
            if (restart)
            {
                cell.player.targetTexture = null;
                cell.player.Stop();
            }
            cell.player.Prepare();
        }
    }

    private void CreateGrid(string status)
    {
        gridRoot = new GameObject("Comparison Grid", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(Image));
        gridRoot.transform.SetParent(transform, false);
        var canvas = gridRoot.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 100;
        var scaler = gridRoot.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920, 1080);
        scaler.matchWidthOrHeight = 0.5f;
        var background = gridRoot.GetComponent<Image>();
        background.color = new Color(0.04f, 0.05f, 0.07f);
        background.raycastTarget = false;
        gridStatus = CreateLabel(gridRoot.transform, status);
        Stretch(gridStatus.rectTransform);
    }

    private static TextMeshProUGUI CreateLabel(Transform parent, string text)
    {
        var label = new GameObject("Label", typeof(RectTransform), typeof(TextMeshProUGUI)).GetComponent<TextMeshProUGUI>();
        label.transform.SetParent(parent, false);
        label.text = text;
        label.fontSize = 22;
        label.alignment = TextAlignmentOptions.Center;
        label.raycastTarget = false;
        return label;
    }

    private static void Stretch(RectTransform rect)
    {
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
    }

    private void CreateRepeatGrid(string title, int[] repeats)
    {
        var bar = new GameObject("Motion and parameters", typeof(RectTransform), typeof(Image)).GetComponent<Image>();
        bar.transform.SetParent(gridRoot.transform, false);
        bar.color = new Color(0.10f, 0.12f, 0.15f);
        bar.raycastTarget = false;
        var barRect = bar.rectTransform;
        barRect.anchorMin = new Vector2(0, 1);
        barRect.anchorMax = Vector2.one;
        barRect.offsetMin = new Vector2(0, -HeaderHeight);
        barRect.offsetMax = Vector2.zero;
        var titleLabel = CreateLabel(bar.transform, title);
        titleLabel.fontSize = 20;
        Stretch(titleLabel.rectTransform);

        layoutPanels = new RectTransform[repeats.Length];
        for (int i = 0; i < repeats.Length; i++)
        {
            var panel = new GameObject($"Layout {repeats[i]}", typeof(RectTransform)).GetComponent<RectTransform>();
            layoutPanels[i] = panel;
            panel.SetParent(gridRoot.transform, false);
            panel.anchorMin = panel.anchorMax = panel.pivot = new Vector2(0.5f, 1f);
            PlaceTopLabel(panel, repeats[i].ToString(), LayoutNumberHeight).fontSize = 16;
        }
        lastLayoutSize = Vector2.zero;
        UpdateRepeatLayout();
        gridStatus.transform.SetAsLastSibling();
    }

    private void UpdateRepeatLayout()
    {
        if (layoutPanels == null) return;
        Vector2 size = ((RectTransform)gridRoot.transform).rect.size;
        if (lastLayoutSize == size) return;
        lastLayoutSize = size;

        int columns = Mathf.Min(2, layoutPanels.Length);
        int rows = (layoutPanels.Length + columns - 1) / columns;
        float usableHeight = size.y - HeaderHeight - LayoutGap * (rows + 1);
        float widthFromScreen = (size.x - LayoutGap * (columns + 1)) / columns;
        float widthFromHeight = (usableHeight / rows - LayoutNumberHeight) * 16f / 9f;
        float width = Mathf.Max(0, Mathf.Min(widthFromScreen, widthFromHeight));
        float height = LayoutNumberHeight + width * 9f / 16f;
        for (int i = 0; i < layoutPanels.Length; i++)
        {
            int row = i / columns;
            int itemsInRow = Mathf.Min(columns, layoutPanels.Length - row * columns);
            float centeredColumn = i % columns - (itemsInRow - 1) * 0.5f;
            RectTransform panel = layoutPanels[i];
            panel.sizeDelta = new Vector2(width, height);
            panel.anchoredPosition = new Vector2(centeredColumn * (width + LayoutGap),
                -HeaderHeight - LayoutGap - row * (height + LayoutGap));
        }
    }

    private static TextMeshProUGUI PlaceTopLabel(Transform panel, string title, float height)
    {
        var label = CreateLabel(panel, title);
        RectTransform rect = label.rectTransform;
        rect.anchorMin = new Vector2(0, 1);
        rect.anchorMax = Vector2.one;
        rect.offsetMin = new Vector2(0, -height);
        rect.offsetMax = Vector2.zero;
        return label;
    }

    private static void AddVideoCaption(RectTransform video, string title)
    {
        var caption = new GameObject("Caption", typeof(RectTransform), typeof(Image)).GetComponent<Image>();
        caption.transform.SetParent(video, false);
        caption.color = new Color(0.04f, 0.05f, 0.07f, 0.85f);
        caption.raycastTarget = false;

        var label = CreateLabel(caption.transform, title);
        label.fontSize = 16;
        Stretch(label.rectTransform);

        RectTransform rect = caption.rectTransform;
        rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
        rect.anchoredPosition = new Vector2(4, -4);
        rect.sizeDelta = new Vector2(Mathf.Ceil(label.preferredWidth) + 12, 21);
    }

    // Videos per layout panel in a repeat grid: four for triplets, three for fresh pairs.
    private int cellsPerPanel = 4;

    private void CreatePlayer(int index, string path, string title)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Missing {Path.GetFileName(path)}.");
        var decoder = new GameObject(title, typeof(RectTransform), typeof(VideoPlayer));
        var panel = (RectTransform)decoder.transform;
        bool hasLayoutNumber = layoutPanels != null;
        Transform parent = hasLayoutNumber ? layoutPanels[index / cellsPerPanel] : gridRoot.transform;
        panel.SetParent(parent, false);
        int position = hasLayoutNumber ? index % cellsPerPanel : index % 4;
        float left = (position % 2) * 0.5f;
        float bottom = position < 2 ? 0.5f : 0f;
        float numberHeight = hasLayoutNumber ? LayoutNumberHeight : 0f;
        float inset = hasLayoutNumber ? 1f : 4f;
        panel.anchorMin = new Vector2(left, bottom);
        panel.anchorMax = new Vector2(left + 0.5f, bottom + 0.5f);
        panel.offsetMin = new Vector2(inset, inset - numberHeight * bottom);
        panel.offsetMax = new Vector2(-inset, -inset - numberHeight * (bottom + 0.5f));

        var area = (RectTransform)new GameObject("Video Area", typeof(RectTransform)).transform;
        area.SetParent(panel, false);
        Stretch(area);
        if (!hasLayoutNumber)
        {
            PlaceTopLabel(panel, title, ClipLabelHeight);
            area.offsetMax = new Vector2(0, -ClipLabelHeight);
        }
        var image = new GameObject("Video", typeof(RectTransform), typeof(RawImage)).GetComponent<RawImage>();
        image.transform.SetParent(area, false);
        image.raycastTarget = false;
        image.enabled = false;
        var aspect = image.gameObject.AddComponent<AspectRatioFitter>();
        aspect.aspectMode = AspectRatioFitter.AspectMode.FitInParent;
        if (hasLayoutNumber) AddVideoCaption(image.rectTransform, title);

        var player = decoder.GetComponent<VideoPlayer>();
        var cell = new Cell { player = player, image = image, aspect = aspect, fileName = Path.GetFileName(path) };
        cells[index] = cell;

        player.source = VideoSource.Url;
        player.url = new Uri(path).AbsoluteUri;
        player.renderMode = VideoRenderMode.RenderTexture;
        player.aspectRatio = VideoAspectRatio.FitInside;
        player.audioOutputMode = VideoAudioOutputMode.None;
        player.playOnAwake = false;
        player.isLooping = false;
        player.waitForFirstFrame = true;
        player.skipOnDrop = true;
        player.timeUpdateMode = VideoTimeUpdateMode.UnscaledGameTime;
        player.timeReference = VideoTimeReference.ExternalTime;
        player.errorReceived += (_, message) =>
        {
            if (index < cells.Length && cells[index] == cell) loadError = $"{cell.fileName} · {message}";
        };
    }

    private bool AllPrepared()
    {
        foreach (Cell cell in cells)
            if (!cell.player.isPrepared) return false;
        return true;
    }

    private bool BindPreparedClips()
    {
        bool nativeBatch = batch.frameCount == 0;
        int longestClip = 0;
        foreach (Cell cell in cells)
        {
            VideoPlayer player = cell.player;
            if (cell.texture != null)
            {
                player.targetTexture = cell.texture;
                continue;
            }
            if (!player.canSetTime || Math.Abs(player.frameRate - batch.frameRate) > 0.01f ||
                player.frameCount == 0 || player.frameCount > int.MaxValue ||
                player.width == 0 || player.height == 0 ||
                player.width > SystemInfo.maxTextureSize || player.height > SystemInfo.maxTextureSize ||
                (!nativeBatch && player.frameCount != (ulong)batch.frameCount))
            {
                Fail($"{cell.fileName} has a different frame rate or frame count, or cannot seek.");
                return false;
            }
            cell.lastFrame = (long)player.frameCount - 1;
            longestClip = Math.Max(longestClip, (int)player.frameCount);
            cell.texture = new RenderTexture((int)player.width, (int)player.height, 0, RenderTextureFormat.ARGB32);
            if (!cell.texture.Create())
            {
                Fail($"Could not create a render texture for {cell.fileName}.");
                return false;
            }
            cell.aspect.aspectRatio = (float)player.width / player.height;
            cell.image.texture = cell.texture;
            player.targetTexture = cell.texture;
        }
        if (longestClip > 0) batch.frameCount = longestClip;
        return true;
    }

    private bool AllAtStart()
    {
        foreach (Cell cell in cells)
            if (cell.player.frame != 0) return false;
        return true;
    }

    private void RewindPlayers()
    {
        time = 0;
        operationStarted = Time.realtimeSinceStartupAsDouble;
        state = State.Seeking;
        foreach (Cell cell in cells)
        {
            VideoPlayer player = cell.player;
            cell.atEnd = cell.lastFrame == 0;
            player.Pause();
            player.externalReferenceTime = 0;
            if (player.frame != 0) player.frame = 0;
        }
    }

    private void StartPlayers()
    {
#if UNITY_EDITOR
        if (gridRecording != null && !BeginGridCapture()) return;
#endif
        startedAt = Time.realtimeSinceStartupAsDouble;
        state = State.Playing;
        gridStatus.enabled = false;
        foreach (Cell cell in cells)
        {
            cell.image.enabled = true;
            if (!cell.atEnd) cell.player.Play();
        }
    }

    private void AdvanceCell(Cell cell)
    {
        if (cell.atEnd) return;
        double end = cell.lastFrame / (double)batch.frameRate;
        cell.player.externalReferenceTime = Math.Min(time, end);
        if (time < end) return;

        cell.atEnd = true;
        cell.player.Pause();
        if (cell.player.frame != cell.lastFrame) cell.player.frame = cell.lastFrame;
    }

    private void Fail(string message)
    {
        ReleasePlayers();
        state = State.Failed;
        CreateGrid(message);
        Debug.LogError($"[BaselineComparisonPlayer] {message}");
    }

    private void ReleasePlayers()
    {
#if UNITY_EDITOR
        CompleteGridCapture(false);
#endif
        foreach (Cell cell in cells)
        {
            if (cell == null) continue;
            if (cell.player != null)
            {
                cell.player.Stop();
                cell.player.targetTexture = null;
            }
            if (cell.texture != null)
            {
                cell.texture.Release();
                Destroy(cell.texture);
            }
        }
        if (gridRoot != null)
        {
            gridRoot.SetActive(false);
            Destroy(gridRoot);
        }
        gridRoot = null;
        gridStatus = null;
        layoutPanels = null;
        cells = Array.Empty<Cell>();
        batch = null;
        loadError = null;
    }

#if UNITY_EDITOR
    private bool BeginGridCapture()
    {
        try
        {
            gridCapture = new FlockGridCapture();
            gridCapture.Start(0, 0, "baseline", Path.GetDirectoryName(gridRecordingPath),
                includeParameters: false, finalPath: gridRecordingPath);
            return true;
        }
        catch (Exception exception)
        {
            gridRecording.TrySetException(exception);
            Fail(exception.Message);
            return false;
        }
    }

    private void CompleteGridCapture(bool complete)
    {
        if (gridRecording == null) return;
        var pending = gridRecording;
        gridRecording = null;
        try
        {
            string output = gridCapture?.Finish(complete);
            if (complete) pending.TrySetResult((output, false));
            else pending.TrySetException(new IOException("The comparison grid recording was interrupted."));
        }
        catch (Exception exception)
        {
            pending.TrySetException(exception);
        }
        finally
        {
            gridCapture = null;
            gridRecordingPath = null;
        }
    }
#endif

    public void MoveLegacyComparison(int direction)
    {
        if (!CanMoveLegacyComparison(direction)) return;

        legacyColumn += direction;
        if (legacyColumn < 0) gridIndex--;
        else if (legacyColumn >= legacyColumnCount)
        {
            gridIndex++;
            legacyColumn = 0;
        }
        PlayLegacyComparison();
    }

}
