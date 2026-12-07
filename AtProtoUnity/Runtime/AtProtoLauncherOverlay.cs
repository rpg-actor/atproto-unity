using System;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace AtProtoUnity
{
    public enum AtProtoOverlayMode { Auto, Always, Never }

    // Draws the Atmosphere overlay inside the game, for when no window can show over it, as in exclusive fullscreen.
    // The launcher renders the overlay and confirms what it does; the game shows its frames and sends it the
    // player's input while it is open. Stop gameplay input while IsOpen.
    public sealed class AtProtoLauncherOverlay : MonoBehaviour
    {
        const int HeaderBytes = 64;

        public AtProtoLogin Login;
        // Auto draws it in exclusive fullscreen only; elsewhere the launcher shows its own overlay window.
        public AtProtoOverlayMode Mode = AtProtoOverlayMode.Auto;
        // Lower is drawn over other OnGUI and gets input first.
        public int GuiDepth = -1000;

        public bool IsEngine { get; private set; }
        public bool IsOpen { get; private set; }
        // From the launcher painting a frame to it being uploaded here, and the upload's own cost.
        public float FrameLatencyMs { get; private set; }
        public float UploadMs { get; private set; }
        // From a click or key going out to the first frame painted after it.
        public float InputLatencyMs { get; private set; }

        AtProtoLauncher launcher;
        int overlayVersion = -1;
        string sentMode;
        Vector2Int sentSize;
        string mapName;
        MemoryMappedFile map;
        MemoryMappedViewAccessor view;
        IntPtr frame;
        long frameBytes;
        uint seq;
        Texture2D texture;
        JArray events = new();
        double inputSentAt;
        Vector2 mouse = new(-1, -1);
        CursorLockMode savedLock;
        bool savedVisible;

        static double Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        void OnEnable() => AtProtoLauncher.OverlayInGame = true;
        void OnDisable() => AtProtoLauncher.OverlayInGame = false;

        void Update()
        {
            var current = Login != null ? Login.Launcher : null;
            if (current != launcher)
            {
                launcher = current;
                sentMode = null;
                overlayVersion = -1;
            }
            if (launcher == null || !launcher.IsConnected)
            {
                SetOpen(false);
                CloseMap();
                return;
            }

            IsEngine = Application.platform != RuntimePlatform.WebGLPlayer && (Mode == AtProtoOverlayMode.Always
                || Mode == AtProtoOverlayMode.Auto && Screen.fullScreenMode == FullScreenMode.ExclusiveFullScreen);
            var mode = IsEngine ? "engine" : "desktop";
            var size = new Vector2Int(Screen.width, Screen.height);
            if (mode != sentMode || size != sentSize)
            {
                sentMode = mode;
                sentSize = size;
                launcher.Notify("overlayMode", new JObject { ["mode"] = mode, ["width"] = size.x, ["height"] = size.y });
            }

            if (launcher.OverlayVersion != overlayVersion)
            {
                overlayVersion = launcher.OverlayVersion;
                if (launcher.OverlayMap != mapName)
                    OpenMap(launcher.OverlayMap);
                SetOpen(launcher.OverlayOpen && IsEngine);
            }
            if (!IsEngine)
                SetOpen(false);

            if (IsOpen)
                ReadFrame();
            if (events.Count > 0)
            {
                launcher.Notify("overlayInput", new JObject { ["events"] = events });
                events = new JArray();
            }
        }

        void SetOpen(bool open)
        {
            if (open == IsOpen)
                return;
            IsOpen = open;
            mouse = new Vector2(-1, -1);
            if (open)
            {
                savedLock = Cursor.lockState;
                savedVisible = Cursor.visible;
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
            else
            {
                Cursor.lockState = savedLock;
                Cursor.visible = savedVisible;
            }
        }

        void OpenMap(string name)
        {
            CloseMap();
            mapName = name;
            if (string.IsNullOrEmpty(name))
                return;
            try
            {
                map = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read)
                    : MemoryMappedFile.CreateFromFile(name, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
                view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                frame = view.SafeMemoryMappedViewHandle.DangerousGetHandle() + (int)view.PointerOffset;
                frameBytes = view.Capacity - HeaderBytes;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                UnityEngine.Debug.LogWarning("Could not open the overlay's frames: " + exception.Message);
                CloseMap();
                mapName = name;
            }
        }

        void CloseMap()
        {
            view?.Dispose();
            map?.Dispose();
            view = null;
            map = null;
            frame = IntPtr.Zero;
            mapName = null;
            seq = 0;
        }

        // The launcher bumps seq to odd before writing a frame and to even after, so a frame copied while seq
        // stayed the same and even is whole.
        void ReadFrame()
        {
            if (frame == IntPtr.Zero)
                return;
            var started = (uint)Marshal.ReadInt32(frame);
            if (started == seq || (started & 1) != 0)
                return;
            var width = Marshal.ReadInt32(frame, 4);
            var height = Marshal.ReadInt32(frame, 8);
            var painted = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(frame, 16));
            if (width <= 0 || height <= 0 || (long)width * height * 4 > frameBytes)
                return;
            if (texture == null || texture.width != width || texture.height != height)
            {
                Destroy(texture);
                texture = new Texture2D(width, height, TextureFormat.BGRA32, false)
                {
                    wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave
                };
            }

            var watch = Stopwatch.StartNew();
            texture.LoadRawTextureData(frame + HeaderBytes, width * height * 4);
            Thread.MemoryBarrier();
            if ((uint)Marshal.ReadInt32(frame) != started)
                return;
            texture.Apply(false);
            seq = started;
            UploadMs = Mathf.Lerp(UploadMs, (float)watch.Elapsed.TotalMilliseconds, 0.2f);
            FrameLatencyMs = Mathf.Lerp(FrameLatencyMs, (float)(Now - painted), 0.2f);
            if (inputSentAt > 0 && painted >= inputSentAt)
            {
                InputLatencyMs = (float)(Now - inputSentAt);
                inputSentAt = 0;
            }
        }

        void OnGUI()
        {
            if (launcher == null || !IsEngine)
                return;
            GUI.depth = GuiDepth;
            var e = Event.current;
            if (e.type == EventType.KeyDown && e.keyCode == KeyCode.F8 && e.shift)
            {
                launcher.Notify("overlayShow", new JObject { ["open"] = !IsOpen, ["width"] = Screen.width, ["height"] = Screen.height });
                e.Use();
                return;
            }
            if (!IsOpen)
                return;

            var scale = new Vector2(
                launcher.OverlayWidth > 0 ? launcher.OverlayWidth / (float)Screen.width : 1,
                launcher.OverlayHeight > 0 ? launcher.OverlayHeight / (float)Screen.height : 1);
            var at = Vector2.Scale(e.mousePosition, scale);
            switch (e.type)
            {
                case EventType.Repaint:
                    if (texture != null)
                        GUI.DrawTextureWithTexCoords(new Rect(0, 0, Screen.width, Screen.height), texture, new Rect(0, 1, 1, -1));
                    if (at != mouse)
                    {
                        mouse = at;
                        Add("mouseMove", e, at);
                    }
                    return;
                case EventType.MouseDown:
                case EventType.MouseUp:
                    var input = Add(e.type == EventType.MouseDown ? "mouseDown" : "mouseUp", e, at);
                    input["button"] = e.button switch { 1 => "right", 2 => "middle", _ => "left" };
                    input["clickCount"] = Mathf.Max(1, e.clickCount);
                    inputSentAt = Now;
                    break;
                case EventType.MouseDrag:
                    mouse = at;
                    Add("mouseMove", e, at)["button"] = "left";
                    break;
                case EventType.ScrollWheel:
                    var wheel = Add("mouseWheel", e, at);
                    wheel["deltaX"] = -e.delta.x * 40;
                    wheel["deltaY"] = -e.delta.y * 40;
                    break;
                case EventType.KeyDown:
                case EventType.KeyUp:
                    var key = KeyName(e.keyCode);
                    if (key != null)
                        Add(e.type == EventType.KeyDown ? "keyDown" : "keyUp", e, null)["keyCode"] = key;
                    if (e.type == EventType.KeyDown && e.character >= ' ')
                        Add("char", e, null)["keyCode"] = e.character.ToString();
                    inputSentAt = Now;
                    break;
                default:
                    return;
            }
            e.Use();
        }

        JObject Add(string type, Event e, Vector2? at)
        {
            var input = new JObject { ["type"] = type };
            if (at is Vector2 point)
            {
                input["x"] = Mathf.RoundToInt(point.x);
                input["y"] = Mathf.RoundToInt(point.y);
            }
            var modifiers = new JArray();
            if (e.shift) modifiers.Add("shift");
            if (e.control) modifiers.Add("control");
            if (e.alt) modifiers.Add("alt");
            if (e.command) modifiers.Add("meta");
            if (modifiers.Count > 0)
                input["modifiers"] = modifiers;
            events.Add(input);
            return input;
        }

        // Electron's names for the keys a panel needs; text itself goes as char events.
        static string KeyName(KeyCode key)
        {
            if (key >= KeyCode.A && key <= KeyCode.Z)
                return ((char)('A' + (key - KeyCode.A))).ToString();
            if (key >= KeyCode.Alpha0 && key <= KeyCode.Alpha9)
                return ((char)('0' + (key - KeyCode.Alpha0))).ToString();
            return key switch
            {
                KeyCode.Backspace => "Backspace",
                KeyCode.Delete => "Delete",
                KeyCode.Return or KeyCode.KeypadEnter => "Enter",
                KeyCode.Tab => "Tab",
                KeyCode.Escape => "Escape",
                KeyCode.Space => "Space",
                KeyCode.UpArrow => "Up",
                KeyCode.DownArrow => "Down",
                KeyCode.LeftArrow => "Left",
                KeyCode.RightArrow => "Right",
                KeyCode.Home => "Home",
                KeyCode.End => "End",
                KeyCode.PageUp => "PageUp",
                KeyCode.PageDown => "PageDown",
                _ => null
            };
        }

        void OnDestroy()
        {
            SetOpen(false);
            CloseMap();
            Destroy(texture);
        }
    }
}
