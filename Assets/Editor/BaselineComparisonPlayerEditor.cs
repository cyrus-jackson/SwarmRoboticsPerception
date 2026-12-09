#if UNITY_EDITOR
using System;
using System.IO;
using UnityEditor;
using UnityEngine;

[CustomEditor(typeof(BaselineComparisonPlayer))]
public sealed class BaselineComparisonPlayerEditor : Editor
{
    private string loadedFolder;
    private (string id, string label)[] options = Array.Empty<(string, string)>();
    private string[] labels = Array.Empty<string>();
    private string error;
    private bool recording;
    private string recordingMessage;
    private MessageType recordingMessageType;

    public override void OnInspectorGUI()
    {
        serializedObject.Update();
        SerializedProperty folder = serializedObject.FindProperty("batchFolder");
        SerializedProperty comparison = serializedObject.FindProperty("selectedComparison");

        EditorGUILayout.BeginHorizontal();
        string path = EditorGUILayout.DelayedTextField("Batch Folder", folder.stringValue);
        if (GUILayout.Button("Browse…", GUILayout.Width(75)))
        {
            string start = string.IsNullOrWhiteSpace(path) ? Application.dataPath : Path.GetFullPath(path);
            string selected = EditorUtility.OpenFolderPanel("Choose a LightSync folder", Directory.Exists(start) ? start : Application.dataPath, "");
            if (!string.IsNullOrEmpty(selected))
            {
                string relative = FileUtil.GetProjectRelativePath(selected);
                path = string.IsNullOrEmpty(relative) ? selected : relative;
            }
        }
        EditorGUILayout.EndHorizontal();

        if (path != folder.stringValue)
        {
            folder.stringValue = path;
            comparison.stringValue = "";
        }
        if (loadedFolder != path) RefreshOptions(path);

        if (!string.IsNullOrEmpty(error)) EditorGUILayout.HelpBox(error, MessageType.Warning);
        if (options.Length > 0)
        {
            int selected = Array.FindIndex(options, option => option.id == comparison.stringValue);
            if (selected < 0 && !string.IsNullOrEmpty(comparison.stringValue))
                EditorGUILayout.HelpBox("The saved comparison is unavailable. Choose a motion and parameter set.", MessageType.Warning);
            int next = EditorGUILayout.Popup("Motion & Parameters", selected + 1, labels);
            if (next != selected + 1)
                comparison.stringValue = next == 0 ? "" : options[next - 1].id;
        }

        bool changed = serializedObject.ApplyModifiedProperties();
        if (changed && Application.isPlaying && error == null && !string.IsNullOrWhiteSpace(path))
            ((BaselineComparisonPlayer)target).ApplySelection();
        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Refresh Choices")) RefreshOptions(path);
        using (new EditorGUI.DisabledScope(recording || !Application.isPlaying || string.IsNullOrWhiteSpace(path)))
        {
            if (GUILayout.Button("Apply Selection"))
                ((BaselineComparisonPlayer)target).ApplySelection();
        }
        EditorGUILayout.EndHorizontal();

        var player = (BaselineComparisonPlayer)target;
        using (new EditorGUI.DisabledScope(recording || string.IsNullOrWhiteSpace(path)))
        {
            if (GUILayout.Button("Record Grid Once")) RecordGrid(player, all: false);
            if (GUILayout.Button("Record All Combinations")) RecordGrid(player, all: true);
        }
        if (!string.IsNullOrEmpty(recordingMessage))
            EditorGUILayout.HelpBox(recordingMessage, recordingMessageType);

        bool previous = player.CanMoveLegacyComparison(-1);
        bool nextComparison = player.CanMoveLegacyComparison(1);
        if (previous || nextComparison)
        {
            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(recording || !previous))
                if (GUILayout.Button("Previous Comparison")) player.MoveLegacyComparison(-1);
            using (new EditorGUI.DisabledScope(recording || !nextComparison))
                if (GUILayout.Button("Next Comparison")) player.MoveLegacyComparison(1);
            EditorGUILayout.EndHorizontal();
        }
    }

    private async void RecordGrid(BaselineComparisonPlayer player, bool all)
    {
        recording = true;
        recordingMessage = all ? "Preparing comparison exports…" : "Exporting one pass of the grid…";
        recordingMessageType = MessageType.Info;
        try
        {
            if (all)
            {
                var result = await player.RecordAllGrids((completed, total) =>
                {
                    recordingMessage = $"Exporting comparison {completed + 1} of {total}…";
                    if (this != null) Repaint();
                });
                recordingMessage = $"Saved {result.saved} grids. Already recorded {result.existing}.";
            }
            else
            {
                var result = await player.RecordGridOnce();
                recordingMessage = result.alreadyRecorded ? $"Already recorded\n{result.path}" : $"Saved\n{result.path}";
            }
            Debug.Log($"[BaselineComparisonPlayer] {recordingMessage}", player);
        }
        catch (Exception exception)
        {
            recordingMessage = exception.Message;
            recordingMessageType = MessageType.Error;
        }
        finally
        {
            recording = false;
            if (this != null) Repaint();
        }
    }

    private void RefreshOptions(string path)
    {
        loadedFolder = path;
        options = Array.Empty<(string, string)>();
        error = null;
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            options = BaselineComparisonPlayer.ReadComparisonOptions(path);
            labels = new string[options.Length + 1];
            labels[0] = $"Default · {options[0].label}";
            for (int i = 0; i < options.Length; i++) labels[i + 1] = options[i].label;
        }
        catch (Exception exception)
        {
            error = exception.Message;
        }
    }
}
#endif
