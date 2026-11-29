using System;
using System.Collections.Generic;
using SilverPinesCoop.Sync;
using UnityEngine;

namespace SilverPinesCoop.Runtime
{
    /// <summary>IMGUI drawing: the status lines (top left), the pause / cutscene notice, the centre notice and the
    /// activity label over each teammate's puppet. Called from OnGUI only.</summary>
    internal sealed class CoopOverlay
    {
        private GUIStyle _statusStyle;
        private GUIStyle _noticeStyle;
        private GUIStyle _activityStyle;
        private int _styleHeight;

        public string Status = "";

        public void Draw(string pauseNotice, string message, Dictionary<ulong, Puppet> puppets, PauseSync pause)
        {
            EnsureStyles();
            if (!string.IsNullOrEmpty(pauseNotice))
            {
                var w = Screen.width * 0.6f;
                var h = _noticeStyle.fontSize * 3f;
                GUI.Box(new Rect((Screen.width - w) / 2f, Screen.height * 0.4f, w, h), pauseNotice, _noticeStyle);
            }
            if (!string.IsNullOrEmpty(message))
            {
                var w = Screen.width * 0.6f;
                var h = _noticeStyle.fontSize * 2.4f;
                GUI.Box(new Rect((Screen.width - w) / 2f, Screen.height * 0.55f, w, h), message, _noticeStyle);
            }
            var camera = Camera.main;
            if (camera != null)
                foreach (var pair in puppets)
                {
                    var activity = pause.Activity(pair.Key);
                    if (string.IsNullOrEmpty(activity) || !pair.Value.TryGetWorldPosition(out var position))
                        continue;
                    var screen = camera.WorldToScreenPoint(position + Vector3.up * 1.35f);
                    if (screen.z <= 0f)
                        continue;
                    const float width = 220f;
                    var height = _activityStyle.fontSize * 1.6f;
                    Shadowed(new Rect(screen.x - width / 2f, Screen.height - screen.y - height / 2f, width, height), activity,
                             _activityStyle);
                }
            if (!Plugin.Cfg.ShowStatus.Value || string.IsNullOrEmpty(Status))
                return;
            Shadowed(new Rect(12f, 8f, Screen.width * 0.5f, _statusStyle.fontSize * 11f), Status, _statusStyle);
        }

        private static void Shadowed(Rect area, string text, GUIStyle style)
        {
            var color = GUI.color;
            GUI.color = Color.black;
            GUI.Label(new Rect(area.x + 1f, area.y + 1f, area.width, area.height), text, style);
            GUI.color = color;
            GUI.Label(area, text, style);
        }

        /// <summary>Text sized for the window: the default IMGUI font is tiny at 1440p / 1600p.</summary>
        private void EnsureStyles()
        {
            if (_statusStyle != null && _styleHeight == Screen.height)
                return;
            _styleHeight = Screen.height;
            _statusStyle = new GUIStyle(GUI.skin.label) { fontSize = Math.Max(14, Screen.height / 60), wordWrap = false };
            _noticeStyle = new GUIStyle(GUI.skin.box) { fontSize = Math.Max(18, Screen.height / 32), alignment = TextAnchor.MiddleCenter };
            _activityStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = Math.Max(16, Screen.height / 48), alignment = TextAnchor.MiddleCenter, wordWrap = false,
                normal = { textColor = Color.white },
            };
        }
    }
}
