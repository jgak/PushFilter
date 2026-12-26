// Filtre les notifications que l'extension Pushbullet affiche dans Firefox.
// Elles passent par Windows : on les lit et on les retire avec UserNotificationListener.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Threading;
using Windows.Foundation;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace PushFilter
{
    public class BrowserWatcher
    {
        const int Ahead = 20; // identifiants explorés après le dernier connu
        readonly Func<Notification, Verdict> decide;
        readonly Func<bool> enabled;
        readonly AutoResetEvent wake = new AutoResetEvent(false);
        readonly Native.WinEventProc proc;
        readonly Dictionary<int, IntPtr> hooks = new Dictionary<int, IntPtr>();
        volatile bool browserRunning, appeared;
        uint last;

        public event Action<string> Problem; // null : tout va bien

        public BrowserWatcher(Func<Notification, Verdict> decide, Func<bool> enabled)
        {
            this.decide = decide; this.enabled = enabled; proc = OnWinEvent;
        }

        public void Start()
        {
            var hook = new Thread(HookLoop) { IsBackground = true, Name = "browser-hook" };
            hook.SetApartmentState(ApartmentState.STA);
            hook.Start();
            var work = new Thread(Work) { IsBackground = true, Name = "browser-work", Priority = ThreadPriority.AboveNormal };
            work.SetApartmentState(ApartmentState.MTA);
            work.Start();
        }

        // ---- Repérage de la bannière de Windows (processus ShellExperienceHost)

        void HookLoop()
        {
            var t = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(3) };
            t.Tick += delegate { Attach(); };
            t.Start();
            Attach();
            Dispatcher.Run();
        }

        void Attach()
        {
            browserRunning = enabled() && Pids("firefox").Count > 0;
            HashSet<int> ids = browserRunning ? Pids("ShellExperienceHost") : new HashSet<int>();
            foreach (int gone in hooks.Keys.Where(k => !ids.Contains(k)).ToList()) { Native.UnhookWinEvent(hooks[gone]); hooks.Remove(gone); }
            foreach (int id in ids.Where(i => !hooks.ContainsKey(i)))
            {
                IntPtr h = Native.SetWinEventHook(Native.EVENT_OBJECT_LOCATIONCHANGE, Native.EVENT_OBJECT_UNCLOAKED, IntPtr.Zero, proc, (uint)id, 0, 0);
                if (h != IntPtr.Zero) hooks[id] = h;
            }
            if (browserRunning == (last == 0)) wake.Set(); // à initialiser, ou à remettre à zéro après une pause
        }

        static HashSet<int> Pids(string name)
        {
            Process[] ps = Process.GetProcessesByName(name);
            var ids = new HashSet<int>(ps.Select(p => p.Id));
            foreach (Process p in ps) p.Dispose();
            return ids;
        }

        void OnWinEvent(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (idObject != 0 || ev != Native.EVENT_OBJECT_UNCLOAKED && ev != Native.EVENT_OBJECT_LOCATIONCHANGE) return;
            var sb = new StringBuilder(64);
            Native.GetClassName(hwnd, sb, 64);
            if (sb.ToString() != "Windows.UI.Core.CoreWindow") return;
            if (ev == Native.EVENT_OBJECT_UNCLOAKED) appeared = true;
            wake.Set();
        }

        // ---- Lecture et retrait

        void Work()
        {
            while (true)
            {
                try { Loop(); }
                catch (Exception ex) // API absente (Windows 10 avant 1607) ou service indisponible
                {
                    Trace.WriteLine(ex);
                    Report("Firefox non filtré : Windows ne donne pas accès aux notifications");
                    last = 0;
                    Thread.Sleep(30000);
                }
            }
        }

        void Report(string s) { if (Problem != null) Problem(s); }

        void Loop()
        {
            UserNotificationListener listener = UserNotificationListener.Current;
            DateTime quietUntil = DateTime.MinValue;
            while (true)
            {
                wake.WaitOne();
                if (!browserRunning) { last = 0; continue; }
                if (last == 0)
                {
                    if (listener.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed && Wait(listener.RequestAccessAsync()) != UserNotificationListenerAccessStatus.Allowed)
                    {
                        Report("Firefox non filtré : autorisez l'accès aux notifications dans les paramètres de Windows");
                        Thread.Sleep(30000);
                        continue;
                    }
                    last = Math.Max(1, Newest(listener));
                    Report(null);
                    continue;
                }
                bool first = appeared;
                appeared = false;
                // Les mouvements de la bannière servent aux notifications qui s'enchaînent, sans relire à chaque image.
                if (!first && DateTime.UtcNow < quietUntil) continue;
                bool found = Scan(listener);
                if (!found && first) last = Math.Max(last, Newest(listener)); // trop de retard : on se recale (lent)
                quietUntil = DateTime.UtcNow.AddMilliseconds(700);
            }
        }

        // La liste complète demande 2 à 3 s ; les identifiants se suivent, on demande donc directement les suivants.
        bool Scan(UserNotificationListener listener)
        {
            uint from = last;
            int misses = 0;
            bool found = false;
            for (uint id = from + 1; id <= from + Ahead && misses < (found ? 2 : Ahead); id++)
            {
                UserNotification n = null;
                try { n = listener.GetNotification(id); } catch (Exception) { } // identifiant libre
                if (n == null) { misses++; continue; }
                misses = 0; found = true; last = id;
                Handle(listener, n);
            }
            return found;
        }

        void Handle(UserNotificationListener listener, UserNotification n)
        {
            try
            {
                if (!n.AppInfo.AppUserModelId.StartsWith("Firefox", StringComparison.Ordinal)) return;
                NotificationBinding b = n.Notification.Visual.GetBinding(KnownNotificationBindings.ToastGeneric);
                if (b == null) return;
                List<AdaptiveNotificationText> texts = b.GetTextElements().ToList();
                // Firefox limite le titre à deux lignes pour les extensions, pas pour les sites web : on ne touche pas aux sites.
                if (texts.Count == 0 || !texts[0].Hints.ContainsKey("hint-maxLines")) return;
                var content = new Notification
                {
                    Kind = Kind.Browser, App = "Firefox", Title = texts[0].Text.Trim(),
                    Text = string.Join("\n", texts.Skip(1).Select(t => t.Text)).Trim()
                };
                if (decide(content).Block) listener.RemoveNotification(n.Id);
            }
            catch (Exception ex) { Trace.WriteLine(ex); } // retirée entre-temps, ou contenu illisible : on la laisse
        }

        static uint Newest(UserNotificationListener listener)
        {
            IReadOnlyList<UserNotification> all = Wait(listener.GetNotificationsAsync(NotificationKinds.Toast));
            return all.Count == 0 ? 0 : all.Max(n => n.Id);
        }

        static T Wait<T>(IAsyncOperation<T> op)
        {
            while (op.Status == AsyncStatus.Started) Thread.Sleep(5);
            return op.GetResults();
        }
    }
}
