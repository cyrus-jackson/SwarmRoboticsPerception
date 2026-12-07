using System;
using System.IO;
using UnityEngine;
using UnityEngine.Video;

/// <summary>Loads one completed comparison batch and controls every clip on a shared timeline.</summary>
[DisallowMultipleComponent]
public sealed class BaselineComparisonPlayer : MonoBehaviour
{
    [Tooltip("SimRecorder LightSync batch folder. Accepts an absolute path or a path relative to the project folder.")]
    [SerializeField] private string batchFolder;
    [SerializeField] private string selectedComparison;
    [SerializeField, HideInInspector] private string[] selectedColumns;

    public static (string id, string label)[] ReadComparisonOptions(string folder)
    {
        var catalog = BaselineLightSyncCatalog.Load(BaselineComparisonBatch.ResolvePath(folder));
        return catalog.groups.ConvertAll(group => (group.id, group.Label)).ToArray();
    }

    public bool ApplySelection() => PlayComparison(batchFolder);

#if UNITY_EDITOR
    public System.Threading.Tasks.Task<(string path, bool alreadyRecorded)> RecordGridOnce()
    {
        string path = BaselineComparisonBatch.ResolvePath(batchFolder);
        if (File.Exists(Path.Combine(path, BaselineLightSyncCatalog.ManifestName)))
        {
            var comparison = ReadLightSyncComparison(path);
            return BaselineGridRecording.Start(comparison.files, comparison.manifest.frameRate);
        }

        string[] folders = ReadLegacyGridFolders(path);
        int currentGrid = gridFolders.Length > 0 ? Array.IndexOf(folders, gridFolders[gridIndex]) : -1;
        int column = currentGrid >= 0 ? legacyColumn : 0;
        string folder = folders[Math.Max(0, currentGrid)];
        var manifest = ReadLegacyManifest(folder);
        return BaselineGridRecording.Start(LegacyClipPaths(folder, column), manifest.frameRate);
    }
#endif

    public bool CanMoveLegacyComparison(int direction)
    {
        if (!Application.isPlaying || !isActiveAndEnabled || gridFolders.Length == 0) return false;
        if (direction == -1) return gridIndex > 0 || legacyColumn > 0;
        return direction == 1 && (gridIndex < gridFolders.Length - 1 || legacyColumn < legacyColumnCount - 1);
    }

    private enum State { Empty, Preparing, Seeking, Playing, Failed }

    private sealed class Cell
    {
        internal VideoPlayer player;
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
    private string loadError;
    private double operationStarted;
    private double startedAt;
    private double time;

    private const float DecoderTimeout = 30f;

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
                    if (ValidatePreparedClips()) RewindPlayers();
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
                time = now - startedAt;
                if (time >= batch.frameCount / (double)batch.frameRate)
                {
                    RewindPlayers();
                    break;
                }
                foreach (Cell cell in cells) AdvanceCell(cell);
                break;
        }
    }

    public bool PlayComparison(string folder)
    {
        if (!Application.isPlaying || !isActiveAndEnabled) return false;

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
            if (File.Exists(Path.Combine(path, BaselineLightSyncCatalog.ManifestName)))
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
        var comparison = ReadLightSyncComparison(path);
        OpenComparison(comparison.manifest, comparison.files);
        return true;
    }

    private (BaselineComparisonBatch manifest, string[] files) ReadLightSyncComparison(string path)
    {
        var catalog = BaselineLightSyncCatalog.Load(path);
        var group = string.IsNullOrEmpty(selectedComparison)
            ? catalog.groups[0] : catalog.groups.Find(option => option.id == selectedComparison);
        if (group == null) throw new InvalidDataException("Choose an available motion and parameter set in the Inspector.");

        return (new BaselineComparisonBatch { frameRate = catalog.FrameRate },
            Array.ConvertAll(BaselineComparisonBatch.Rows, row => Path.Combine(path, group.clips[(int)row].fileName + ".mp4")));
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
            OpenComparison(manifest, LegacyClipPaths(path, legacyColumn));
            return true;
        }
        catch (Exception exception)
        {
            Fail(exception.Message);
            return false;
        }
    }

    private void OpenComparison(BaselineComparisonBatch manifest, string[] clipPaths)
    {
        cells = new Cell[BaselineComparisonBatch.Rows.Length];
        for (int row = 0; row < BaselineComparisonBatch.Rows.Length; row++)
            CreatePlayer(row, clipPaths[row]);

        batch = manifest;
        state = State.Preparing;
        operationStarted = Time.realtimeSinceStartupAsDouble;
        time = 0;
        foreach (Cell cell in cells) cell.player.Prepare();
    }

    private void CreatePlayer(int index, string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Missing {Path.GetFileName(path)}.");
        var decoder = new GameObject(Path.GetFileNameWithoutExtension(path), typeof(VideoPlayer));
        decoder.transform.SetParent(transform, false);
        var player = decoder.GetComponent<VideoPlayer>();
        var cell = new Cell { player = player, fileName = Path.GetFileName(path) };
        cells[index] = cell;

        player.source = VideoSource.Url;
        player.url = path;
        player.renderMode = VideoRenderMode.APIOnly;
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

    private bool ValidatePreparedClips()
    {
        bool nativeBatch = batch.frameCount == 0;
        int longestClip = 0;
        foreach (Cell cell in cells)
        {
            VideoPlayer player = cell.player;
            if (!player.canSetTime || Math.Abs(player.frameRate - batch.frameRate) > 0.01f ||
                player.frameCount == 0 || player.frameCount > int.MaxValue ||
                (!nativeBatch && player.frameCount != (ulong)batch.frameCount))
            {
                Fail($"{cell.fileName} has a different frame rate or frame count, or cannot seek.");
                return false;
            }
            cell.lastFrame = (long)player.frameCount - 1;
            longestClip = Math.Max(longestClip, (int)player.frameCount);
        }
        batch.frameCount = longestClip;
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
        startedAt = Time.realtimeSinceStartupAsDouble;
        state = State.Playing;
        foreach (Cell cell in cells)
            if (!cell.atEnd) cell.player.Play();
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
        Debug.LogError($"[BaselineComparisonPlayer] {message}");
    }

    private void ReleasePlayers()
    {
        foreach (Cell cell in cells)
        {
            if (cell == null) continue;
            if (cell.player != null)
            {
                cell.player.Stop();
                Destroy(cell.player.gameObject);
            }
        }
        cells = Array.Empty<Cell>();
        batch = null;
        loadError = null;
    }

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

    private void OnGUI()
    {
        if (!Application.isPlaying || Event.current.type != EventType.Repaint) return;

        GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), Texture2D.blackTexture);
        if (batch == null || state == State.Preparing || state == State.Seeking) return;

        VideoPlayer source = cells[0].player;
        float aspect = source.height > 0 ? source.width / (float)source.height : 16f / 9f;
        float width = Mathf.Min(Screen.width, Screen.height * aspect) * 0.5f;
        float height = width / aspect;
        float left = Screen.width * 0.5f - width;
        float top = Screen.height * 0.5f - height;

        for (int i = 0; i < cells.Length; i++)
        {
            Texture texture = cells[i].player.texture;
            if (texture != null)
            {
                var rect = new Rect(left + (i % 2) * width, top + (i / 2) * height, width, height);
                GUI.DrawTexture(rect, texture, ScaleMode.ScaleToFit, false);
            }
        }
    }
}
