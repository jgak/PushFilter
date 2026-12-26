// Repère les fenêtres de notification de Pushbullet, lit leur contenu par l'accessibilité (UI Automation) et ferme celles à bloquer.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Threading;

namespace PushFilter
{
    public class Verdict { public bool Block; public BlockMode Mode; }

    public class Watcher
    {
        readonly string processName;
        readonly Func<Notification, Verdict> decide;
        readonly Func<bool> maskFirst;
        readonly BlockingCollection<IntPtr> queue = new BlockingCollection<IntPtr>();
        readonly HashSet<IntPtr> seen = new HashSet<IntPtr>();
        readonly ConcurrentDictionary<IntPtr, DateTime> masked = new ConcurrentDictionary<IntPtr, DateTime>();
        readonly Native.WinEventProc proc;
        readonly Dictionary<int, IntPtr> hooks = new Dictionary<int, IntPtr>();
        Dispatcher dispatcher;
        bool? lastConnected;

        public event Action<bool> ConnectedChanged;
        public event Action Unreadable;

        public Watcher(string processName, Func<Notification, Verdict> decide, Func<bool> maskFirst)
        {
            this.processName = processName; this.decide = decide; this.maskFirst = maskFirst;
            proc = OnWinEvent;
        }

        public void Start()
        {
            var hookThread = new Thread(HookLoop) { IsBackground = true, Name = "hook", Priority = ThreadPriority.Highest };
            hookThread.SetApartmentState(ApartmentState.STA);
            hookThread.Start();
            var worker = new Thread(WorkLoop) { IsBackground = true, Name = "worker", Priority = ThreadPriority.AboveNormal };
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }

        public void Stop()
        {
            if (dispatcher != null) dispatcher.Invoke(new Action(delegate
            {
                foreach (IntPtr h in hooks.Values) Native.UnhookWinEvent(h);
                hooks.Clear();
            }));
            foreach (IntPtr h in masked.Keys) Unmask(h);
        }

        void HookLoop()
        {
            dispatcher = Dispatcher.CurrentDispatcher;
            var attach = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(2) };
            attach.Tick += delegate { Attach(); };
            attach.Start();
            // Filet de sécurité : jamais de notification laissée invisible. Délai large, car une rafale peut occuper Pushbullet plusieurs secondes.
            var safety = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(500) };
            safety.Tick += delegate
            {
                foreach (var kv in masked) if (DateTime.UtcNow - kv.Value > TimeSpan.FromSeconds(10)) Unmask(kv.Key);
            };
            safety.Start();
            Attach();
            Dispatcher.Run();
        }

        // Pushbullet peut être lancé, relancé ou mis à jour à tout moment.
        void Attach()
        {
            Process[] ps = Process.GetProcessesByName(processName);
            var ids = new HashSet<int>(ps.Select(p => p.Id));
            foreach (Process p in ps) p.Dispose();
            foreach (int gone in hooks.Keys.Where(k => !ids.Contains(k)).ToList())
            {
                Native.UnhookWinEvent(hooks[gone]);
                hooks.Remove(gone);
                seen.Clear();
            }
            foreach (int id in ids.Where(i => !hooks.ContainsKey(i)))
            {
                IntPtr h = Native.SetWinEventHook(Native.EVENT_OBJECT_DESTROY, Native.EVENT_OBJECT_SHOW, IntPtr.Zero, proc, (uint)id, 0, 0);
                if (h == IntPtr.Zero) continue;
                hooks[id] = h;
                int pid = id;
                Native.EnumWindows(delegate(IntPtr w, IntPtr l)
                {
                    uint wp; Native.GetWindowThreadProcessId(w, out wp);
                    if (wp == pid && Native.IsWindowVisible(w)) OnShow(w);
                    return true;
                }, IntPtr.Zero);
            }
            bool c = hooks.Count > 0;
            if (lastConnected != c) { lastConnected = c; if (ConnectedChanged != null) ConnectedChanged(c); }
        }

        void OnWinEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (idObject != 0 || idChild != 0 || hwnd == IntPtr.Zero) return;
            if (ev == Native.EVENT_OBJECT_DESTROY)
            {
                DateTime d;
                seen.Remove(hwnd); masked.TryRemove(hwnd, out d);
            }
            else if (ev == Native.EVENT_OBJECT_SHOW) OnShow(hwnd);
        }

        void OnShow(IntPtr hwnd)
        {
            if (seen.Contains(hwnd) || !LooksLikeNotification(hwnd)) return;
            seen.Add(hwnd);
            if (maskFirst()) Mask(hwnd);
            queue.Add(hwnd);
        }

        // Premier tri rapide ; la confirmation vient de la lecture du contenu.
        static bool LooksLikeNotification(IntPtr hwnd)
        {
            var sb = new StringBuilder(256);
            Native.GetClassName(hwnd, sb, 256);
            if (!sb.ToString().StartsWith("HwndWrapper[", StringComparison.Ordinal)) return false;
            if (Native.GetWindowTextLength(hwnd) > 0) return false;
            int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE);
            if ((ex & Native.WS_EX_LAYERED) == 0) return false;
            Native.RECT r; Native.GetWindowRect(hwnd, out r);
            double width = (r.Right - r.Left) / Native.SystemScale;
            return width > 330 && width < 350; // largeur fixe de 340 dans Pushbullet
        }

        // Une région vide rend la fenêtre invisible sans changer son état pour Pushbullet.
        void Mask(IntPtr h)
        {
            masked[h] = DateTime.UtcNow;
            Native.SetWindowRgn(h, Native.CreateRectRgn(0, 0, 0, 0), true);
        }
        void Unmask(IntPtr h)
        {
            DateTime d;
            if (masked.TryRemove(h, out d) && Native.IsWindow(h)) Native.SetWindowRgn(h, IntPtr.Zero, true);
        }

        void WorkLoop()
        {
            foreach (IntPtr hwnd in queue.GetConsumingEnumerable())
            {
                bool closing = false;
                try
                {
                    Popup p = null;
                    for (int i = 0; i < 4 && p == null && Native.IsWindow(hwnd); i++)
                    {
                        if (i > 0) Thread.Sleep(60);
                        p = Popup.Read(hwnd);
                    }
                    if (p == null) { if (Native.IsWindow(hwnd) && Unreadable != null) Unreadable(); continue; }
                    if (!p.IsNotification) continue;
                    Verdict v = decide(p.Content);
                    if (v.Block) { closing = true; p.Close(v.Mode); }
                }
                catch (Exception ex) { closing = false; Trace.WriteLine(ex); }
                finally { if (!closing) Unmask(hwnd); }
            }
        }
    }

    class Popup
    {
        IntPtr hwnd;
        AutomationElement closeButton, dismissButton;
        public bool IsNotification;
        public Notification Content;

        // null : contenu pas encore lisible.
        public static Popup Read(IntPtr hwnd)
        {
            try
            {
                var cr = new CacheRequest { TreeScope = TreeScope.Subtree, TreeFilter = Automation.RawViewCondition, AutomationElementMode = AutomationElementMode.Full };
                cr.Add(AutomationElement.NameProperty);
                cr.Add(AutomationElement.AutomationIdProperty);
                cr.Add(AutomationElement.ClassNameProperty);
                cr.Add(AutomationElement.ControlTypeProperty);
                AutomationElement root = AutomationElement.FromHandle(hwnd).GetUpdatedCache(cr);
                var p = new Popup { hwnd = hwnd };
                List<AutomationElement> children = root.CachedChildren.Cast<AutomationElement>().ToList();
                if (children.Count == 0) return null;
                AutomationElement body = children.FirstOrDefault(c => c.Cached.ClassName == "NotificationControl");
                if (body == null) return p;

                var texts = new Dictionary<string, string>();
                var labels = new List<string>();
                p.Walk(body, null, texts, labels);
                if (!texts.ContainsKey("Title")) return null;
                p.IsNotification = true;
                p.Content = Notification.Parse(Get(texts, "Title"), Get(texts, "Message"), Get(texts, "ContextMessage"), Get(texts, "Link"), labels);
                return p;
            }
            catch (ElementNotAvailableException) { return null; }
            catch (COMException) { return null; }
            catch (InvalidOperationException) { return null; }
            catch (ArgumentException) { return null; }
        }

        static string Get(Dictionary<string, string> d, string k) { string v; return d.TryGetValue(k, out v) ? v : ""; }

        void Walk(AutomationElement e, AutomationElement button, Dictionary<string, string> texts, List<string> labels)
        {
            foreach (AutomationElement c in e.CachedChildren)
            {
                AutomationElement b = button;
                if (c.Cached.ControlType == ControlType.Button)
                {
                    b = c;
                    if (closeButton == null) closeButton = c; // le X est le premier bouton de la fenêtre
                }
                else if (c.Cached.ControlType == ControlType.Text)
                {
                    string id = c.Cached.AutomationId, name = c.Cached.Name ?? "";
                    if (id == "Label")
                    {
                        labels.Add(name);
                        if (name == "Dismiss") dismissButton = b;
                        if (closeButton == b) closeButton = null;
                    }
                    else if (id.Length > 0 && !texts.ContainsKey(id)) texts[id] = name;
                }
                Walk(c, b, texts, labels);
            }
        }

        public void Close(BlockMode mode)
        {
            AutomationElement b = mode == BlockMode.DismissRemote ? dismissButton : mode == BlockMode.CloseLocal ? closeButton : null;
            if (b == null) { PostClose(); return; }
            // Windows attend environ 2 s la réponse d'une fenêtre qui se ferme : hors de la file, pour ne pas retarder les suivantes.
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { ((InvokePattern)b.GetCurrentPattern(InvokePattern.Pattern)).Invoke(); }
                catch (Exception ex) { Trace.WriteLine(ex); PostClose(); } // fenêtre déjà fermée : sans effet
            });
        }

        void PostClose()
        {
            Native.PostMessage(hwnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
    }

    static class Native
    {
        public const uint EVENT_OBJECT_DESTROY = 0x8001, EVENT_OBJECT_SHOW = 0x8002, EVENT_OBJECT_LOCATIONCHANGE = 0x800B, EVENT_OBJECT_UNCLOAKED = 0x8018, WM_CLOSE = 0x10;
        public const int GWL_EXSTYLE = -20, WS_EX_LAYERED = 0x80000;
        public delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
        public delegate bool EnumProc(IntPtr h, IntPtr l);
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc p, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr h);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern int SetWindowRgn(IntPtr h, IntPtr rgn, bool redraw);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateRectRgn(int l, int t, int r, int b);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("gdi32.dll")] static extern int GetDeviceCaps(IntPtr dc, int i);
        public static readonly double SystemScale = ReadScale();
        static double ReadScale()
        {
            IntPtr dc = GetDC(IntPtr.Zero);
            int dpi = GetDeviceCaps(dc, 88);
            ReleaseDC(IntPtr.Zero, dc);
            return dpi > 0 ? dpi / 96.0 : 1.0;
        }
    }
}
