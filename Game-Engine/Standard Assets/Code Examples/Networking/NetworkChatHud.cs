#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Game_Engine.Core;
using Game_Engine.Core.Input;
using Game_Engine.Core.Networking;

namespace Game_Engine.Core.Component.UI
{
    /// <summary>
    /// Simple chat HUD — shows <see cref="NetworkChat"/> lines and sends on Enter via
    /// <see cref="UIInputField.OnEndEdit"/>. Wire child names to a log <see cref="UIText"/> and input field.
    /// </summary>
    [ComponentCategory("Samples/Networking")]
    public sealed class NetworkChatHud : Behavior
    {
        [Persist] public string LogTextName { get; set; } = "Chat Log";
        [Persist] public string InputFieldName { get; set; } = "Chat Input";
        [Persist] public int MaxLines { get; set; } = 12;
        [Persist] public bool FocusInputOnTilde { get; set; } = true;

        UIText? _log;
        UIInputField? _input;
        RectTransform? _inputRt;
        Canvas? _canvas;
        readonly List<string> _lines = new();
        Action<int, string>? _handler;
        Action<string>? _endEdit;
        bool _wasMouseDown;

        public override void Start()
        {
            var root = gameObject;
            if (root == null) return;
            _canvas = GetComponent<Canvas>() ?? FindCanvasUp(root);

            var logGo = FindChild(root, LogTextName) ?? SampleFind(LogTextName);
            var inputGo = FindChild(root, InputFieldName) ?? SampleFind(InputFieldName);
            _log = logGo?.Behaviors.OfType<UIText>().FirstOrDefault();
            _input = inputGo?.Behaviors.OfType<UIInputField>().FirstOrDefault();
            _inputRt = inputGo?.Behaviors.OfType<RectTransform>().FirstOrDefault();

            _handler = OnChat;
            NetworkChat.OnMessage += _handler;

            if (_input != null)
            {
                _endEdit = OnEndEdit;
                _input.OnEndEdit += _endEdit;
            }

            AppendLine("Chat ready — type below, Enter to send.");
        }

        public override void OnDestroy()
        {
            if (_handler != null)
                NetworkChat.OnMessage -= _handler;
            if (_input != null && _endEdit != null)
                _input.OnEndEdit -= _endEdit;
        }

        public override void Update()
        {
            if (FocusInputOnTilde && _input != null && Input.Input.GetKeyDown(KeyCode.OemTilde))
            {
                _input.Focus();
                return;
            }

            if (_canvas == null || _input == null || _inputRt == null) return;
            bool mouseIsDown = Input.Input.GetMouse(MouseButton.Left);
            bool clicked = mouseIsDown && !_wasMouseDown;
            _wasMouseDown = mouseIsDown;
            if (!clicked) return;

            var vp = Input.Input.ViewportSize;
            if (vp.X <= 0 || vp.Y <= 0) return;
            var canvasRect = _canvas.GetCanvasRect(vp.X, vp.Y);
            float scale = _canvas.GetScaleFactor(vp.X, vp.Y);
            var mousePos = Input.Input.MousePosition;
            var canvasPoint = new Vector2(mousePos.X / scale, (vp.Y - mousePos.Y) / scale);
            if (_inputRt.ContainsScreenPoint(canvasPoint, in canvasRect))
                _input.Focus();
        }

        void OnEndEdit(string text)
        {
            if (!NetworkManager.IsActive) return;
            text = text?.Trim() ?? "";
            if (text.Length == 0) return;
            NetworkChat.Send(text);
            if (_input != null)
                _input.Text = "";
        }

        void OnChat(int peerId, string message)
        {
            AppendLine($"[P{peerId}] {message}");
        }

        void AppendLine(string line)
        {
            if (_log == null) return;
            _lines.Add(line);
            int max = Math.Max(4, MaxLines);
            while (_lines.Count > max)
                _lines.RemoveAt(0);
            _log.Text = string.Join("\n", _lines);
        }

        static Canvas? FindCanvasUp(GameObject? go)
        {
            for (var n = go; n != null; n = n.Parent)
            {
                var c = n.Behaviors.OfType<Canvas>().FirstOrDefault();
                if (c != null) return c;
            }
            return Canvas.All.FirstOrDefault();
        }

        static GameObject? SampleFind(string name)
        {
            foreach (var root in SceneService.Root)
            {
                var hit = FindChild(root, name);
                if (hit != null) return hit;
            }
            return null;
        }

        static GameObject? FindChild(GameObject? parent, string name)
        {
            if (parent == null) return null;
            foreach (var child in parent.Children)
            {
                if (child.Name == name) return child;
                var found = FindChild(child, name);
                if (found != null) return found;
            }
            return null;
        }
    }
}
