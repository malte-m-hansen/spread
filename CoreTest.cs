using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;

namespace Spread;

/// <summary>
/// `--core-test`: config loading/saving (in a temp folder: your real config.json is not touched), the taskbar restore decision,
/// the restart hand-over of the single-instance lock, and the wallpaper cache eviction.
/// </summary>
internal static class CoreTest
{
    static int _fail;
    static void Check(string name, bool ok, string detail = "") { Console.WriteLine($"  {(ok ? "ok  " : "FAIL")} {name}{(ok ? "" : "  " + detail)}"); if (!ok) _fail++; }

    public static int Run()
    {
        TaskbarChecks();
        TaskbarModeChecks();
        HotkeyChecks();
        FullscreenChecks();
        StillFullscreenChecks();
        ConfigChecks();
        ConfigMergeChecks();
        RestartChecks();
        WallpaperChecks();
        WallpaperSizeChecks();
        TickRecoveryChecks();
        DpiRectChecks();
        MinimizedPlacementChecks();
        VersionChecks();
        AppBarChecks();
        DpiChecks();
        AutostartTaskChecks();
        ResultsLayoutChecks();
        AltMenuChecks();
        HotEdgeChecks();
        SnapshotChecks();
        Console.WriteLine(_fail == 0 ? "CORE TEST PASSED" : $"CORE TEST FAILED ({_fail})");
        return _fail == 0 ? 0 : 1;
    }

    // The string based InZone as it was before the rewrite: the reference for the new one.
    static bool OldInZone(string edge, POINT p, RECT m, int t)
    {
        string e = edge.ToLowerInvariant();
        bool top = p.Y < m.Top + t, bottom = p.Y >= m.Bottom - t, left = p.X < m.Left + t, right = p.X >= m.Right - t;
        return e switch
        {
            "bottom" => bottom, "top" => top, "left" => left, "right" => right,
            "top-left" => top && left, "top-right" => top && right,
            "bottom-left" => bottom && left, "bottom-right" => bottom && right,
            _ => false
        };
    }

    static void HotEdgeChecks()
    {
        Console.WriteLine("Hot edge geometry and raw input gate:");
        string[] names = { "bottom", "top", "left", "right", "top-left", "top-right", "bottom-left", "bottom-right", "none", "Bottom-Right", "TOP", "bogus", "" };
        var mons = new[] { new RECT { Left = 0, Top = 0, Right = 1920, Bottom = 1080 }, new RECT { Left = -2560, Top = -200, Right = 0, Bottom = 1240 } };
        int bad = 0, total = 0; string first = "";
        foreach (var name in names)
        {
            var k = HotEdgeGeometry.ParseEdge(name);
            foreach (var m in mons)
                for (int x = m.Left - 5; x <= m.Right + 5; x += 7)
                    for (int y = m.Top - 5; y <= m.Bottom + 5; y += 7)
                        foreach (int t in new[] { 1, 60 })
                        {
                            var p = new POINT { X = x, Y = y };
                            total++;
                            if (OldInZone(name, p, m, t) != HotEdgeGeometry.InZone(k, p, m, t)) { if (bad++ == 0) first = $"{name} {x},{y} t={t}"; }
                        }
            // exact boundaries
            foreach (var m in mons)
                foreach (var (x, y) in new[] { (m.Left, m.Top), (m.Left + 59, m.Top + 59), (m.Left + 60, m.Top + 60), (m.Right - 1, m.Bottom - 1), (m.Right - 60, m.Bottom - 60), (m.Right - 61, m.Bottom - 61), (m.Right, m.Bottom) })
                {
                    var p = new POINT { X = x, Y = y };
                    total++;
                    if (OldInZone(name, p, m, 60) != HotEdgeGeometry.InZone(k, p, m, 60)) { if (bad++ == 0) first = $"{name} {x},{y} edge"; }
                }
        }
        Check($"InZone equals the old string version ({total} cases, 8 edges + none, negative monitor)", bad == 0, $"{bad} differ, first: {first}");
        Check("ParseEdge: case-insensitive, unknown is None", HotEdgeGeometry.ParseEdge("Top-Left") == EdgeKind.TopLeft && HotEdgeGeometry.ParseEdge("BOTTOM") == EdgeKind.Bottom
            && HotEdgeGeometry.ParseEdge("none") == EdgeKind.None && HotEdgeGeometry.ParseEdge("x") == EdgeKind.None && HotEdgeGeometry.ParseEdge(null) == EdgeKind.None
            && HotEdgeGeometry.ParseEdge("right") == EdgeKind.Right && HotEdgeGeometry.ParseEdge("bottom-right") == EdgeKind.BottomRight);

        var mon = new RECT { Left = -1920, Top = 0, Right = 0, Bottom = 1080 };
        POINT At(int x, int y) => new POINT { X = x, Y = y };
        Check("Distance: single edges", HotEdgeGeometry.Distance(EdgeKind.Top, At(-100, 30), mon) == 30 && HotEdgeGeometry.Distance(EdgeKind.Bottom, At(-100, 1000), mon) == 79
            && HotEdgeGeometry.Distance(EdgeKind.Left, At(-1900, 500), mon) == 20 && HotEdgeGeometry.Distance(EdgeKind.Right, At(-50, 500), mon) == 49);
        Check("Distance: zero on the edge pixel, clamped when outside", HotEdgeGeometry.Distance(EdgeKind.Bottom, At(-5, 1079), mon) == 0 && HotEdgeGeometry.Distance(EdgeKind.Top, At(-5, -40), mon) == 0
            && HotEdgeGeometry.Distance(EdgeKind.Right, At(300, 5), mon) == 0 && HotEdgeGeometry.Distance(EdgeKind.Left, At(-3000, 5), mon) == 0);
        Check("Distance: a corner uses the larger axis distance", HotEdgeGeometry.Distance(EdgeKind.TopLeft, At(-1900, 300), mon) == 300 && HotEdgeGeometry.Distance(EdgeKind.TopRight, At(-100, 20), mon) == 99
            && HotEdgeGeometry.Distance(EdgeKind.BottomLeft, At(-1000, 1070), mon) == 920 && HotEdgeGeometry.Distance(EdgeKind.BottomRight, At(-30, 1000), mon) == 79);
        Check("Distance: None is int.MaxValue", HotEdgeGeometry.Distance(EdgeKind.None, At(0, 0), mon) == int.MaxValue);
        Check("Distance 0 means inside the 1 px zone", HotEdgeGeometry.Distance(EdgeKind.Bottom, At(-1, 1079), mon) == 0 && HotEdgeGeometry.InZone(EdgeKind.Bottom, At(-1, 1079), mon, 1)
            && HotEdgeGeometry.Distance(EdgeKind.Bottom, At(-1, 1078), mon) == 1 && !HotEdgeGeometry.InZone(EdgeKind.Bottom, At(-1, 1078), mon, 1));

        Check("NextPollMs: on the edge 4, near 8, mid 16, far 50 (boundaries)", HotEdgeGeometry.NextPollMs(0, 60) == 4 && HotEdgeGeometry.NextPollMs(1, 60) == 8 && HotEdgeGeometry.NextPollMs(60, 60) == 8
            && HotEdgeGeometry.NextPollMs(61, 60) == 16 && HotEdgeGeometry.NextPollMs(180, 60) == 16 && HotEdgeGeometry.NextPollMs(181, 60) == 50 && HotEdgeGeometry.NextPollMs(int.MaxValue, 60) == 50);
        Check("RawWanted: raw input is on in the mid band (3x near), off beyond", HotEdgeGeometry.RawWanted(0, 60) && HotEdgeGeometry.RawWanted(61, 60) && HotEdgeGeometry.RawWanted(180, 60)
            && !HotEdgeGeometry.RawWanted(181, 60) && !HotEdgeGeometry.RawWanted(int.MaxValue, 60));
        Check("RawFailedAfter: a good registration clears the failure, a bad one sets it", !HotEdgeGeometry.RawFailedAfter(true, true) && HotEdgeGeometry.RawFailedAfter(false, false) && HotEdgeGeometry.RawFailedAfter(false, true) && !HotEdgeGeometry.RawFailedAfter(true, false));

        bool pushOk = true; string pd = "";
        foreach (var name in names)
            foreach (var (x, y) in new[] { (0, 0), (100, 0), (-100, 0), (0, 100), (0, -100), (70, -30), (-70, 30), (-5, -9), (40, 80) })
            {
                string e = name.ToLowerInvariant();
                int px = e.EndsWith("left") ? Math.Max(0, -x) : e.EndsWith("right") ? Math.Max(0, x) : 0;
                int py = e.StartsWith("top") ? Math.Max(0, -y) : e.StartsWith("bottom") ? Math.Max(0, y) : 0;
                if (px + py != HotEdgeGeometry.Pushed(HotEdgeGeometry.ParseEdge(name), x, y)) { pushOk = false; pd = $"{name} {x},{y}"; }
            }
        Check("Pushed equals the old arithmetic for every edge", pushOk, pd);

        var g = new RawInputGate();
        bool? ch;
        bool on = g.Update(false, 0, out ch);
        Check("gate: starts off and reports nothing", !on && ch == null);
        on = g.Update(true, 100, out ch);
        Check("gate: on at once when near, reported once", on && ch == true);
        on = g.Update(true, 104, out ch);
        Check("gate: staying near reports nothing", on && ch == null);
        on = g.Update(false, 200, out ch);
        Check("gate: a brief leave keeps it on", on && ch == null);
        on = g.Update(true, 400, out ch);
        on = g.Update(false, 500, out ch); bool on2 = g.Update(false, 999, out var ch2);
        Check("gate: coming back resets the away time (no off 499 ms after the new leave)", on && on2 && ch == null && ch2 == null);
        on = g.Update(false, 1000, out ch);
        Check("gate: off after 500 ms away, reported once", !on && ch == false);
        on = g.Update(false, 1500, out ch);
        Check("gate: staying away reports nothing more", !on && ch == null);
        on = g.Update(true, 1600, out ch);
        Check("gate: comes back on at once", on && ch == true);
    }

    static void SnapshotChecks()
    {
        Console.WriteLine("Snapshot cache budget and cadence:");
        Check("capture period is 20 s", SnapshotCache.PeriodMs == 20000, SnapshotCache.PeriodMs.ToString());
        Check("sweep every 6th tick", SnapshotCache.SweepEveryTicks == 6, SnapshotCache.SweepEveryTicks.ToString());
        Check("byte cap is 40 MB, entry cap 24", SnapshotCache.MaxBytes == 40L * 1024 * 1024 && SnapshotCache.MaxEntries == 24);

        static IntPtr K(int i) => new IntPtr(i);
        const long MB = 1024 * 1024;
        var e = new System.Collections.Generic.List<(IntPtr, long, long, bool)> { (K(1), 10 * MB, 100, false), (K(2), 10 * MB, 300, false), (K(3), 10 * MB, 200, false) };
        var d = SnapshotBudget.ToDrop(e, 25 * MB, 24);
        Check("budget: over bytes drops the oldest first", d.Count == 1 && d[0] == K(1), string.Join(",", d));
        d = SnapshotBudget.ToDrop(e, 5 * MB, 24);
        Check("budget: keeps dropping until it fits, newest survives", d.Count == 2 && d[0] == K(1) && d[1] == K(3), string.Join(",", d));
        d = SnapshotBudget.ToDrop(e, 100 * MB, 2);
        Check("budget: entry limit drops the oldest", d.Count == 1 && d[0] == K(1), string.Join(",", d));
        d = SnapshotBudget.ToDrop(e, 100 * MB, 24);
        Check("budget: within both limits drops nothing", d.Count == 0);
        d = SnapshotBudget.ToDrop(new[] { (K(7), 90 * MB, 5L, false) }, 40 * MB, 24);
        Check("budget: a single oversize entry is kept", d.Count == 0, string.Join(",", d));
        d = SnapshotBudget.ToDrop(new[] { (K(1), 30 * MB, 1L, false), (K(2), 90 * MB, 2L, false) }, 40 * MB, 24);
        Check("budget: oversize newest is kept, older dropped", d.Count == 1 && d[0] == K(1), string.Join(",", d));
        var ties = new[] { (K(5), MB, 10L, false), (K(3), MB, 10L, false), (K(4), MB, 10L, false) };
        var t1 = SnapshotBudget.ToDrop(ties, MB, 24); var t2 = SnapshotBudget.ToDrop(ties.Reverse().ToArray(), MB, 24);
        Check("budget: ties are deterministic (lowest key first, highest key is the newest)", t1.Count == 2 && t1[0] == K(3) && t1[1] == K(4) && t2.SequenceEqual(t1), string.Join(",", t1) + " / " + string.Join(",", t2));

        // windows that are minimized (keep) cannot be recaptured: they go last
        var mn = new[] { (K(1), 10 * MB, 10L, true), (K(2), 10 * MB, 20L, true), (K(3), 10 * MB, 30L, true), (K(4), 10 * MB, 40L, false), (K(5), 10 * MB, 50L, false), (K(6), 10 * MB, 60L, false) };
        d = SnapshotBudget.ToDrop(mn, 40 * MB, 24);
        Check("budget: normal windows go before older minimized ones", d.Count == 2 && d[0] == K(4) && d[1] == K(5), string.Join(",", d));
        d = SnapshotBudget.ToDrop(mn, 10 * MB, 24);
        Check("budget: minimized ones go only when no normal one is left, oldest first, newest stays", d.Count == 5 && d.SequenceEqual(new[] { K(4), K(5), K(1), K(2), K(3) }), string.Join(",", d));
        d = SnapshotBudget.ToDrop(new[] { (K(1), 10 * MB, 10L, true), (K(2), 10 * MB, 20L, true), (K(3), 10 * MB, 30L, true) }, 15 * MB, 24);
        Check("budget: only minimized ones: oldest first, newest kept", d.Count == 2 && d[0] == K(1) && d[1] == K(2), string.Join(",", d));
        d = SnapshotBudget.ToDrop(new[] { (K(1), 10 * MB, 10L, false), (K(2), 10 * MB, 20L, true) }, 15 * MB, 24);
        Check("budget: a newer minimized entry is kept, the older normal one goes", d.Count == 1 && d[0] == K(1), string.Join(",", d));

        Check("backoff: 50 ms and 400 ms captures allow the next tick, 3000 ms does not",
            SnapshotCache.BackoffMs(50) < SnapshotCache.PeriodMs && SnapshotCache.BackoffMs(400) < SnapshotCache.PeriodMs && SnapshotCache.BackoffMs(3000) > SnapshotCache.PeriodMs,
            $"{SnapshotCache.BackoffMs(50)} {SnapshotCache.BackoffMs(400)} {SnapshotCache.BackoffMs(3000)}");
        Check("backoff: floor is 3 s, then 12x the duration", SnapshotCache.BackoffMs(0) == 3000 && SnapshotCache.BackoffMs(250) == 3000 && SnapshotCache.BackoffMs(300) == 3600, $"{SnapshotCache.BackoffMs(0)} {SnapshotCache.BackoffMs(250)} {SnapshotCache.BackoffMs(300)}");
        Check("sweep ticks are 6, 12, 18 and no others", SnapshotCache.IsSweepTick(6) && SnapshotCache.IsSweepTick(12) && SnapshotCache.IsSweepTick(18)
            && !SnapshotCache.IsSweepTick(1) && !SnapshotCache.IsSweepTick(5) && !SnapshotCache.IsSweepTick(7) && !SnapshotCache.IsSweepTick(11));
    }

    static void ConfigMergeChecks()
    {
        Console.WriteLine("Config merge, nulls, autostart:");
        string dir = Path.Combine(Path.GetTempPath(), "spread-core-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "config.json");
        string oldLog = Log.FilePath;
        try
        {
            Log.FilePath = Path.Combine(dir, "spread.log"); Log.ResetSize();

            File.WriteAllText(file, "{ \"Version\": 17, \"HotEdge\": \"left\", \"FutureThing\": { \"A\": 1 }, \"Dock\": { \"IconSize\": 40, \"NewDockKey\": true } }");
            var c = Config.LoadFrom(file);
            c.Layout = "gnome"; c.Save();
            string saved = File.ReadAllText(file);
            Check("save keeps keys this build does not know (top level and nested)", saved.Contains("FutureThing") && saved.Contains("NewDockKey") && saved.Contains("\"A\": 1"), saved);
            Check("save still writes the change next to them", Config.LoadFrom(file) is { LoadFailed: false, Layout: "gnome", HotEdge: "left" });

            File.WriteAllText(file, "{ \"Version\": 17, \"HotEdge\": \"left\" }");
            c = Config.LoadFrom(file);
            File.WriteAllText(file, "{ \"Version\": 17, \"HotEdge\": \"right\", \"Dock\": { \"IconSize\": 55 } }");   // hand edit while Spread runs
            c.Dock.Enabled = !c.Dock.Enabled; bool dockNow = c.Dock.Enabled; c.Save();
            var back = Config.LoadFrom(file);
            Check("a hand edit made after load survives a Save of another key", back.HotEdge == "right" && back.Dock.IconSize == 55, back.HotEdge + "/" + back.Dock.IconSize);
            Check("the value the app changed is written", back.Dock.Enabled == dockNow);
            c.Dock.Enabled = !dockNow; c.Save();
            Check("a second Save keeps merging (snapshot refreshed after a save)", Config.LoadFrom(file) is { HotEdge: "right" } b2 && b2.Dock.Enabled == !dockNow);

            File.WriteAllText(file, "{ \"Version\":17, \"HotEdge\":\"left\", \"hotedge\":\"right\" }");   // duplicate key: Load accepts it, the merge parse does not
            c = Config.LoadFrom(file);
            c.Layout = "gnome"; c.Save();
            Check("duplicate keys in config.json: a Save still succeeds and the change is in the file", !c.LoadFailed && Config.LoadFrom(file) is { LoadFailed: false, Layout: "gnome" }, File.ReadAllText(file));

            File.WriteAllText(file, "{ \"Version\": 17, \"HotEdge\": \"left\" }");
            c = Config.LoadFrom(file);
            c.Layout = "gnome";
            var hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);   // like a virus scanner: no delete/replace while open
            var release = System.Threading.Tasks.Task.Run(() => { Thread.Sleep(150); hold.Dispose(); });
            c.Save(); release.Wait();
            Check("a config.json held open for a moment: the Save retries the swap and lands", Config.LoadFrom(file) is { LoadFailed: false, Layout: "gnome" }, File.ReadAllText(file));

            File.WriteAllText(file, "{ \"Version\": 17, \"Search\": null, \"HideTaskbar\": null }");
            c = Config.LoadFrom(file);
            Check("a null settings section gets its defaults", !c.LoadFailed && c.Search != null && c.Search.Keys != null && c.HideTaskbar == new Config().HideTaskbar, $"failed={c.LoadFailed}");
            File.WriteAllText(file, "{ \"Version\": 15, \"Search\": { \"Keys\": null } }");
            c = Config.LoadFrom(file);
            Check("a null nested section gets its defaults (and migrations still run)", !c.LoadFailed && c.Search.Keys != null && c.Version == 17, $"failed={c.LoadFailed}");

            Check("autostart: a value pointing elsewhere is refreshed", Program.ShouldRefreshAutostart("old command", "new command"));
            Check("autostart: the same value, or autostart off, is left alone", !Program.ShouldRefreshAutostart("same", "same") && !Program.ShouldRefreshAutostart(null, "new command"));
        }
        finally
        {
            Log.FilePath = oldLog; Log.ResetSize();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    static void AltMenuChecks()
    {
        Console.WriteLine("Alt key and the window menu:");
        const int WM_SYSCOMMAND = 0x0112, WM_KEYDOWN = 0x0100;
        Check("Alt (alone, or with Space or a letter) would open the window menu: that command is blocked",
            OverlayWindow.IsKeyMenuCommand(WM_SYSCOMMAND, (IntPtr)0xF100) && OverlayWindow.IsKeyMenuCommand(WM_SYSCOMMAND, (IntPtr)0xF102));
        Check("other window commands (minimize, close, move) and other messages are left alone",
            !OverlayWindow.IsKeyMenuCommand(WM_SYSCOMMAND, (IntPtr)0xF020) && !OverlayWindow.IsKeyMenuCommand(WM_SYSCOMMAND, (IntPtr)0xF060)
            && !OverlayWindow.IsKeyMenuCommand(WM_SYSCOMMAND, (IntPtr)0xF010) && !OverlayWindow.IsKeyMenuCommand(WM_KEYDOWN, (IntPtr)0xF100));
    }

    static void AutostartTaskChecks()
    {
        Console.WriteLine("Start with Windows (scheduled task):");
        const string cmd = "cmd.exe /c start \"\" /min \"C:\\Program Files\\dotnet\\dotnet.exe\" \"C:\\Spread & Co\\Spread.dll\"";
        var (exe, args) = AutostartTask.Split(cmd);
        Check("the launch command is split into program and arguments", exe == "cmd.exe" && args == "/c start \"\" /min \"C:\\Program Files\\dotnet\\dotnet.exe\" \"C:\\Spread & Co\\Spread.dll\"", exe + " | " + args);
        var (exe2, args2) = AutostartTask.Split("\"C:\\a b\\Spread.exe\"");
        Check("a quoted program path with spaces is one piece", exe2 == "C:\\a b\\Spread.exe" && args2 == "", exe2 + " | " + args2);

        string xml = AutostartTask.BuildXml("CORP\\jane", exe, args + " " + AutostartTask.FromTaskArg, 10);
        System.Xml.Linq.XDocument? doc = null;
        try { doc = System.Xml.Linq.XDocument.Parse(xml); } catch { }
        Check("the task is valid XML (an & in a path is escaped)", doc != null);
        Check("the task runs as the logged-on user at logon, not elevated, after 10 s, without a time limit",
            xml.Contains("<UserId>CORP\\jane</UserId>") && xml.Contains("<LogonTrigger>") && xml.Contains("<Delay>PT10S</Delay>") && xml.Contains("<RunLevel>LeastPrivilege</RunLevel>")
            && xml.Contains("<LogonType>InteractiveToken</LogonType>") && xml.Contains("<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>") && xml.Contains("encoding=\"UTF-16\""));
        Check("the task marks its start so Spread can honour Task Manager's Startup toggle", AutostartTask.ArgumentsOf(xml) == args + " " + AutostartTask.FromTaskArg, AutostartTask.ArgumentsOf(xml) ?? "null");
        Check("a task is rewritten when it is missing or points elsewhere, not when it is current",
            AutostartTask.NeedsUpdate(null, "a") && AutostartTask.NeedsUpdate("a", "b") && !AutostartTask.NeedsUpdate("a", "a"));
        Check("Task Manager's Startup toggle: enabled (02, 06) or never set start Spread, disabled (03, 07) does not",
            AutostartTask.StartApproved(null) && AutostartTask.StartApproved(new byte[0]) && AutostartTask.StartApproved(new byte[] { 2, 0, 0, 0 }) && AutostartTask.StartApproved(new byte[] { 6, 0, 0, 0 })
            && !AutostartTask.StartApproved(new byte[] { 3, 0, 0, 0 }) && !AutostartTask.StartApproved(new byte[] { 7, 0, 0, 0 }));
    }

    static void ResultsLayoutChecks()
    {
        Console.WriteLine("Search results layout:");
        var v = new ResultsView();
        for (int i = 0; i < 3; i++) v.StripPanel.Children.Add(new System.Windows.Controls.Border { Width = 124, Height = 110, Margin = new System.Windows.Thickness(3) });
        v.KeyHint.Text = "Enter: open / go to it   Ctrl: new window   Shift: new window   Ctrl+Shift: run as administrator   Alt: open file location";
        v.Host.Visibility = System.Windows.Visibility.Visible;
        var area = new System.Windows.Controls.Grid { Width = 2000, Height = 900 };
        area.Children.Add(v.Host);
        void Layout() { area.Measure(new System.Windows.Size(2000, 900)); area.Arrange(new System.Windows.Rect(0, 0, 2000, 900)); area.UpdateLayout(); }
        System.Windows.Point At(System.Windows.FrameworkElement e) => e.TranslatePoint(new System.Windows.Point(0, 0), area);
        Layout();
        var first = At((System.Windows.FrameworkElement)v.StripPanel.Children[0]);
        // where the text really is: a stretched TextBlock reports the whole panel width, so use its own width
        double TextCentre() => At(v.KeyHint).X + (v.KeyHint.DesiredSize.Width - v.KeyHint.Margin.Left - v.KeyHint.Margin.Right) / 2;
        double hintCentre = TextCentre();

        // the Everything list arrives: up to 980 wide, much taller than the icon line
        v.FilesBox.Visibility = System.Windows.Visibility.Visible; v.FilesBox.Width = 980;
        v.FilesPanel.Children.Add(new System.Windows.Controls.Border { Height = 320 });
        Layout();
        var after = At((System.Windows.FrameworkElement)v.StripPanel.Children[0]);
        double hintCentreAfter = TextCentre();
        Check("the icons do not move sideways when the file list arrives", Math.Abs(after.X - first.X) < 0.5, $"x {first.X:0.#} -> {after.X:0.#}");
        Check("the icons do not move up or down when the file list arrives", Math.Abs(after.Y - first.Y) < 0.5, $"y {first.Y:0.#} -> {after.Y:0.#}");
        Check("the hint stays centred under the icons", Math.Abs(hintCentreAfter - hintCentre) < 0.5, $"{hintCentre:0.#} -> {hintCentreAfter:0.#}");
        Check("the icons are centred in the results block", Math.Abs((after.X - 3 + 3 * 130 / 2.0) - 1000) < 1, $"centre {after.X - 3 + 3 * 130 / 2.0:0.#}");
    }

    static void DpiChecks()
    {
        Console.WriteLine("Screen scale (DPI):");
        // Spread runs as "dotnet Spread.dll": Windows reads dotnet.exe's manifest, not app.manifest, so the mode must be set in code.
        // In "system aware" mode (what WPF picks otherwise) the bar's reserved space was off by the ratio of two scales after a dock.
        Check("the process is per-monitor DPI aware (v2), not system aware", Dpi.IsPerMonitorV2, Dpi.Describe() + " " + (Dpi.StartupError ?? ""));
        Check("popover x stays on its monitor, in that monitor's own scale", Popover.ClampX(5000, 300, 0, 5120, 1.25) == 4096 - 300 - 8 && Popover.ClampX(-50, 300, 0, 5120, 1.25) == 4);
        Check("popover x on a monitor left of the primary", Popover.ClampX(-3000, 300, -2560, 0, 1.0) == -2560 + 4 && Popover.ClampX(-100, 300, -2560, 0, 1.0) == -308);
    }

    static void AppBarChecks()
    {
        Console.WriteLine("Top bar (AppBar) after a display change:");
        Check("bar height follows the monitor scale (32 DIP)", AppBarMath.HeightPx(32, 96) == 32 && AppBarMath.HeightPx(32, 120) == 40 && AppBarMath.HeightPx(32, 144) == 48 && AppBarMath.HeightPx(32, 192) == 64);
        var mon = new RECT { Left = 0, Top = 0, Right = 5120, Bottom = 2160 };
        RECT Work(int top) => new() { Left = 0, Top = top, Right = 5120, Bottom = 2160 };
        Check("a reservation taller than the bar is a gap (the laptop's 48 px left behind on a 125% monitor = 8 px of wallpaper)", AppBarMath.ReservedGap(mon, Work(48), 40) == 8);
        Check("a matching reservation has no gap; a missing one is negative", AppBarMath.ReservedGap(mon, Work(40), 40) == 0 && AppBarMath.ReservedGap(mon, Work(0), 40) == -40);
        Check("the gap is measured from the monitor's own top (a monitor not at 0,0)", AppBarMath.ReservedGap(new RECT { Left = -2880, Top = -300, Right = 0, Bottom = 1500 }, new RECT { Left = -2880, Top = -252, Right = 0, Bottom = 1500 }, 48) == 0);
        // after a dock/undock the bar window is resized (laptop 2560 px <-> monitor 5120 px) but Windows can leave the new area unpainted: wallpaper shows through
        var small = new RECT { Left = 0, Top = 0, Right = 2560, Bottom = 48 };
        var wide = new RECT { Left = 0, Top = 0, Right = 5120, Bottom = 40 };
        Check("a bar that was never painted, or whose size changed (undock <-> dock), is repainted; the same size is not",
            AppBarMath.NeedsRepaint(null, wide) && AppBarMath.NeedsRepaint(small, wide) && AppBarMath.NeedsRepaint(wide, small) && !AppBarMath.NeedsRepaint(wide, wide));
        Check("the repaint asks for everything now: invalidate, erase, children, update at once, frame (RDW 0x1|0x4|0x80|0x100|0x400)", AppBarMath.RepaintFlags == 0x585u, AppBarMath.RepaintFlags.ToString("x"));
        Check("checking again is bounded: 400 ms, 1 s, 2.5 s, then give up", AppBarMath.SettleDelayMs(0) == 400 && AppBarMath.SettleDelayMs(1) == 1000 && AppBarMath.SettleDelayMs(2) == 2500 && AppBarMath.SettleDelayMs(3) < 0 && AppBarMath.SettleDelayMs(99) < 0);
    }

    static void VersionChecks()
    {
        Console.WriteLine("Version:");
        Check("version strips the commit suffix", AppInfo.Parse("0.1.0+abc123") == "0.1.0" && AppInfo.Parse("1.2.3-beta.1+x") == "1.2.3-beta.1");
        Check("version falls back to dev", AppInfo.Parse(null) == "dev" && AppInfo.Parse("  ") == "dev" && AppInfo.Parse("+abc") == "dev");
        Check("this build has a real version", AppInfo.Version != "dev" && char.IsDigit(AppInfo.Version[0]), AppInfo.Version);
    }

    static void TaskbarModeChecks()
    {
        Console.WriteLine("Taskbar mode memory and restore latch:");
        var m = new TaskbarMode();
        Check("hides are allowed before any restore", m.HideAllowed);
        m.Remember(false);   // autohide start-up
        Check("autohide start-up: a later re-hide keeps the window visible (hideWindow false)", !m.HideWindow);
        m.Remember(true);
        Check("hidden start-up: a later re-hide hides the window again", m.HideWindow);
        m.Latch();
        Check("after a forced restore no hide is allowed", !m.HideAllowed);
    }

    static void HotkeyChecks()
    {
        Console.WriteLine("Hotkey parsing:");
        bool Is(string s, uint mods, uint vk) => HotkeyParser.TryParse(s, out uint m, out uint v) && m == mods && v == vk;
        Check("Ctrl+Alt+Space", Is("Ctrl+Alt+Space", 3, 0x20));
        Check("Ctrl+Alt+1 is the digit 1, not Cancel", Is("Ctrl+Alt+1", 3, 0x31));
        Check("Ctrl+Shift+9", Is("Ctrl+Shift+9", 6, 0x39));
        Check("Ctrl+Alt+12 is rejected", !HotkeyParser.TryParse("Ctrl+Alt+12", out _, out _));
        Check("F5", Is("F5", 0, 0x74));
        Check("Ctrl+Oem3 still works", HotkeyParser.TryParse("Ctrl+Oem3", out _, out uint v3) && v3 == 0xC0);
        Check("garbage is rejected", !HotkeyParser.TryParse("Ctrl+Banana", out _, out _) && !HotkeyParser.TryParse("", out _, out _) && !HotkeyParser.TryParse("Ctrl+", out _, out _));
    }

    static void FullscreenChecks()
    {
        Console.WriteLine("Top bar z-order:");
        Check("no fullscreen app: the bar is topmost", TopBarWindow.ZOrderFor(false) == Native.HWND_TOPMOST);
        Check("fullscreen app open: the bar stays behind", TopBarWindow.ZOrderFor(true) != Native.HWND_TOPMOST && TopBarWindow.ZOrderFor(true) == (IntPtr)1);
    }

    static void StillFullscreenChecks()
    {
        Console.WriteLine("Top bar fullscreen flag that never got cleared:");
        var mon = new RECT { Left = 0, Top = 0, Right = 2560, Bottom = 1440 };
        var full = mon;
        var normal = new RECT { Left = 100, Top = 100, Right = 900, Bottom = 700 };
        var other = new RECT { Left = 2560, Top = 0, Right = 5120, Bottom = 1440 };
        Check("flag set and a window covers the monitor: still fullscreen", TopBarWindow.StillFullscreen(true, full, true, mon));
        Check("flag set but the foreground window is an ordinary one: cleared", !TopBarWindow.StillFullscreen(true, normal, true, mon));
        Check("flag set but no foreground window (app killed): cleared", !TopBarWindow.StillFullscreen(true, default, false, mon));
        Check("flag set but the fullscreen window is on another monitor: cleared", !TopBarWindow.StillFullscreen(true, other, true, mon));
        Check("flag not set stays not set", !TopBarWindow.StillFullscreen(false, full, true, mon));
        Check("a window larger than the monitor (borderless overscan) counts", TopBarWindow.StillFullscreen(true, new RECT { Left = -8, Top = -8, Right = 2568, Bottom = 1448 }, true, mon));
    }

    static void TaskbarChecks()
    {
        Console.WriteLine("Taskbar restore:");
        Check("forced restore always clears auto-hide", TaskbarControl.ShouldClearAutohide(true, false, null) && TaskbarControl.ShouldClearAutohide(true, true, 1));
        Check("no marker: Spread did not switch auto-hide on, it stays", !TaskbarControl.ShouldClearAutohide(false, false, null));
        Check("marker says auto-hide was off before: cleared", TaskbarControl.ShouldClearAutohide(false, true, 0) && TaskbarControl.ShouldClearAutohide(false, true, 2 /*always on top*/));
        Check("marker says auto-hide was ON before: the user keeps it", !TaskbarControl.ShouldClearAutohide(false, true, 1) && !TaskbarControl.ShouldClearAutohide(false, true, 3));
        Check("unreadable marker: cleared (old behaviour)", TaskbarControl.ShouldClearAutohide(false, true, null));
    }

    static void ConfigChecks()
    {
        Console.WriteLine("Config:");
        string dir = Path.Combine(Path.GetTempPath(), "spread-core-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "config.json");
        string oldLog = Log.FilePath;
        DateTime realStamp = File.Exists(Config.FilePath) ? File.GetLastWriteTimeUtc(Config.FilePath) : DateTime.MinValue;
        try
        {
            Log.FilePath = Path.Combine(dir, "spread.log"); Log.ResetSize();

            File.WriteAllText(file, "{\n  // my settings\n  \"Version\": 15,\n  \"HotEdge\": \"top\",\n  \"Dock\": { \"IconSize\": 40, },\n}\n");
            var c = Config.LoadFrom(file);
            Check("comments and trailing commas are accepted", !c.LoadFailed && c.HotEdge == "top" && c.Dock.IconSize == 40, $"failed={c.LoadFailed} edge={c.HotEdge}");

            const string broken = "{ \"Version\": 15, \"HotEdge\": \"top\" \"Layout\": \"gnome\" }";
            File.WriteAllText(file, broken);
            c = Config.LoadFrom(file);
            Check("broken file: defaults, marked as not loaded", c.LoadFailed && c.HotEdge == new Config().HotEdge);
            c.Dock.Pinned.Add("id:Test"); c.Save();
            Check("broken file is never overwritten by Save", File.ReadAllText(file) == broken);

            File.WriteAllText(file, "null");
            c = Config.LoadFrom(file); c.Save();
            Check("a file holding 'null' counts as unreadable and is kept", c.LoadFailed && File.ReadAllText(file) == "null");

            File.WriteAllText(file, "{ \"Version\": 15, \"HotEdgeDwellMs\": \"fast\" }");
            c = Config.LoadFrom(file);
            Check("a wrongly typed value counts as unreadable", c.LoadFailed);

            File.WriteAllText(file, "{ \"Version\": 15, \"HotEdge\": \"left\", \"HideTaskbar\": \"off\" }");
            c = Config.LoadFrom(file);
            c.Layout = "gnome"; c.Save();
            string saved = File.ReadAllText(file);
            Check("save writes the change", Config.LoadFrom(file) is { LoadFailed: false, Layout: "gnome", HotEdge: "left" });
            Check("save leaves no temporary file behind", !File.Exists(file + ".tmp"));
            Check("derived/internal properties are not written", !saved.Contains("TaskbarManaged") && !saved.Contains("TaskbarWindowHidden") && !saved.Contains("LoadFailed"));

            File.WriteAllText(file, "{ \"Version\": 1, \"HotEdgeDwellMs\": 150 }");
            c = Config.LoadFrom(file);
            Check("old file is migrated and written back", c.Version == 17 && c.HotEdgeDwellMs == 40 && File.ReadAllText(file).Contains("\"Version\": 17"));

            File.Delete(file);
            c = Config.LoadFrom(file);
            Check("missing file is created with defaults", !c.LoadFailed && File.Exists(file) && c.Version == 17);

            File.WriteAllText(file, "{ \"Version\": 15, \"Search\": { \"Keys\": { \"AppAlt\": \"default\" } } }");
            c = Config.LoadFrom(file);
            Check("v16: the old Alt+Enter default on apps becomes open file location, and is written back", c.Version == 17 && c.Search.Keys.AppAlt == "reveal" && File.ReadAllText(file).Contains("\"AppAlt\": \"reveal\""), c.Search.Keys.AppAlt);
            c.Search.Keys.AppAlt = "default"; c.Save();
            Check("v16: a later deliberate choice of default is kept", Config.LoadFrom(file).Search.Keys.AppAlt == "default");
            File.WriteAllText(file, "{ \"Version\": 15, \"Search\": { \"Keys\": { \"AppAlt\": \"copyPath\" } } }");
            Check("v16: another saved Alt action is left alone", Config.LoadFrom(file).Search.Keys.AppAlt == "copyPath");

            File.WriteAllText(file, "{ \"Version\": 16, \"Search\": { \"Keys\": { \"FileCtrl\": \"reveal\", \"FileAlt\": \"copyPath\" } } }");
            c = Config.LoadFrom(file);
            Check("v17: the old file keys (Ctrl = show in Explorer, Alt = copy path) follow the app keys, and are written back", c.Version == 17 && c.Search.Keys.FileCtrl == "openWith" && c.Search.Keys.FileAlt == "reveal" && File.ReadAllText(file).Contains("\"FileAlt\": \"reveal\""), c.Search.Keys.FileCtrl + "/" + c.Search.Keys.FileAlt);
            File.WriteAllText(file, "{ \"Version\": 16, \"Search\": { \"Keys\": { \"FileCtrl\": \"openFolder\", \"FileAlt\": \"openWith\" } } }");
            c = Config.LoadFrom(file);
            Check("v17: file keys that were changed on purpose are left alone", c.Search.Keys.FileCtrl == "openFolder" && c.Search.Keys.FileAlt == "openWith");

            DateTime after = File.Exists(Config.FilePath) ? File.GetLastWriteTimeUtc(Config.FilePath) : DateTime.MinValue;
            Check("the real config.json was not touched", after == realStamp);
        }
        finally
        {
            Log.FilePath = oldLog; Log.ResetSize();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    static void RestartChecks()
    {
        Console.WriteLine("Restart hand-over:");

        // "old" plays the running instance (owns the lock), then ends in the given way; "mine" is the instance started by Restart
        bool Scenario(Action<Mutex> oldInstanceEnds, int waitMs, out long tookMs)
        {
            string name = @"Local\Spread.CoreTest." + Guid.NewGuid().ToString("N");   // fresh per scenario: an existing mutex is not owned by its opener
            using var held = new ManualResetEventSlim();
            var old = new Thread(() =>
            {
                var m = new Mutex(true, name, out _);
                held.Set();
                oldInstanceEnds(m);
            }) { IsBackground = true };
            old.Start();
            held.Wait();
            using var mine = new Mutex(true, name, out bool first);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool got = !first && Program.AcquireAfterRestart(mine, TimeSpan.FromMilliseconds(waitMs));
            tookMs = sw.ElapsedMilliseconds;
            old.Join(5000);
            if (got) try { mine.ReleaseMutex(); } catch { }
            return got;
        }

        Check("lock released by the quitting instance: acquired", Scenario(m => { Thread.Sleep(300); m.ReleaseMutex(); m.Dispose(); }, 5000, out long t1) && t1 >= 200, $"took {t1} ms");
        Check("instance ended by force (abandoned lock): acquired", Scenario(m => Thread.Sleep(300) /* thread ends while owning it */, 5000, out long t2), $"took {t2} ms");
        Check("instance that never quits: gives up after the wait", !Scenario(m => { Thread.Sleep(1500); m.ReleaseMutex(); }, 300, out long t3) && t3 < 1000, $"took {t3} ms");
    }

    static void WallpaperChecks()
    {
        Console.WriteLine("Wallpaper cache:");
        var m1 = new RECT { Left = 0, Top = 0, Right = 2560, Bottom = 1440 };
        var m2 = new RECT { Left = 2560, Top = 0, Right = 5120, Bottom = 1440 };   // same size as m1
        string K(string path, string? mon, RECT r, int pos = 4) => Wallpaper.CacheKey(path, mon, r, pos, 0);
        const string idA = @"\\?\DISPLAY#A#1", idB = @"\\?\DISPLAY#B#2";

        var d = new ConcurrentDictionary<string, int>();
        foreach (var k in new[] { K(@"C:\w\a.jpg", idA, m1), K(@"C:\w\b.jpg", idB, m2) }) d[k] = 1;
        Wallpaper.Evict(d, K(@"C:\w\b.jpg", idB, m2), 3);
        Check("two same-size monitors with different pictures both stay cached", d.Count == 2 && d.ContainsKey(K(@"C:\w\a.jpg", idA, m1)), string.Join(", ", d.Keys));

        d[K(@"C:\w\c.jpg", idA, m1)] = 1;
        Wallpaper.Evict(d, K(@"C:\w\c.jpg", idA, m1), 3);
        Check("a new picture on one monitor evicts only that monitor's old picture",
            !d.ContainsKey(K(@"C:\w\a.jpg", idA, m1)) && d.ContainsKey(K(@"C:\w\c.jpg", idA, m1)) && d.ContainsKey(K(@"C:\w\b.jpg", idB, m2)), string.Join(", ", d.Keys));

        var e = new ConcurrentDictionary<string, int>();
        e[K(@"C:\w\a.jpg", idA, m1, 4)] = 1; e[K(@"C:\w\a.jpg", idA, m1, 2)] = 1;
        Wallpaper.Evict(e, K(@"C:\w\a.jpg", idA, m1, 4), 3);
        Check("a different position mode is a different entry", e.Count == 2);

        var f = new ConcurrentDictionary<string, int>();
        for (int i = 0; i < 5; i++) f[K($@"C:\w\{i}.jpg", "mon" + i, m1)] = 1;
        Wallpaper.Evict(f, K(@"C:\w\4.jpg", "mon4", m1), 3);
        Check("the cache stays capped and keeps the newest", f.Count == 3 && f.ContainsKey(K(@"C:\w\4.jpg", "mon4", m1)), string.Join(", ", f.Keys));

        Check("no monitor id (single monitor): the key still tells monitors apart by their rect",
            K(@"C:\w\a.jpg", null, m1) != K(@"C:\w\a.jpg", null, m2));
    }

    static void WallpaperSizeChecks()
    {
        Console.WriteLine("Wallpaper size and dimming:");
        var t = Wallpaper.TargetSize(10819, 4528, 5120, 2160, 4, 7680, 2160, 0);
        Check("fill on a 5120x2160 monitor: today's size, no cap", t == (5161, 2159), t.ToString());
        t = Wallpaper.TargetSize(10819, 4528, 5120, 2160, 4, 7680, 2160, 2560);
        Check("cap 2560 -> 2560x1071", t == (2560, 1071), t.ToString());
        t = Wallpaper.TargetSize(1920, 1080, 5120, 2160, 4, 7680, 2160, 0);
        Check("a picture smaller than the monitor is never upscaled", t == (1920, 1080), t.ToString());
        t = Wallpaper.TargetSize(4000, 8000, 1000, 500, 4, 1000, 500, 0);
        Check("portrait picture: width covers the monitor, aspect kept", t == (1000, 2000), t.ToString());
        t = Wallpaper.TargetSize(4000, 8000, 1000, 500, 4, 1000, 500, 1500);
        Check("portrait picture with cap: the long side (height) is capped", t == (750, 1500), t.ToString());
        t = Wallpaper.TargetSize(10000, 4000, 2560, 1440, 5, 7680, 2160, 0);
        Check("span uses the virtual desktop size", t == (7680, 3072), t.ToString());
        t = Wallpaper.TargetSize(10000, 4000, 2560, 1440, 4, 7680, 2160, 0);
        Check("other modes use the monitor size", t == (3600, 1440), t.ToString());
        t = Wallpaper.TargetSize(10000, 4000, 2560, 1440, 5, 7680, 2160, 2560);
        Check("span ignores the cap (each monitor shows a slice of the full width)", t == (7680, 3072), t.ToString());
        t = Wallpaper.TargetSize(10000, 4000, 2560, 1440, 4, 7680, 2160, 2560);
        Check("other positions are still capped", t == (2560, 1024), t.ToString());
        t = Wallpaper.TargetSize(10000, 1, 100, 100, 4, 100, 100, 50);
        Check("never below 1 px", t.w >= 1 && t.h >= 1, t.ToString());

        foreach (int mul in new[] { 0, 1, 148, 255 })
        {
            var buf = new byte[] { 0, 1, 2, 255, 255, 255, 255, 0, 10, 100, 200, 77, 128, 127, 3, 9, 250, 251 };
            var old = (byte[])buf.Clone();
            for (int i = 0; i + 3 < old.Length; i += 4) { old[i] = (byte)((old[i] * mul) >> 8); old[i + 1] = (byte)((old[i + 1] * mul) >> 8); old[i + 2] = (byte)((old[i + 2] * mul) >> 8); }
            Wallpaper.Dim(buf, 4, 1, 16, mul);   // 4 px x 1 row, trailing bytes untouched
            Check($"dim with mul {mul} equals the old formula, alpha untouched", buf.AsSpan().SequenceEqual(old), BitConverter.ToString(buf));
        }
        var rows = new byte[3 * 3 * 4]; for (int i = 0; i < rows.Length; i++) rows[i] = (byte)(i * 7);
        var exp = (byte[])rows.Clone();
        for (int i = 0; i < exp.Length; i++) if (i % 4 != 3) exp[i] = (byte)((exp[i] * 148) >> 8);
        Wallpaper.Dim(rows, 3, 3, 12, 148);
        Check("dim over 3x3 rows", rows.AsSpan().SequenceEqual(exp));

        var m = new RECT { Left = 0, Top = 0, Right = 2560, Bottom = 1440 };
        Check("cache key differs per cap", Wallpaper.CacheKey("a.jpg", "m", m, 4, 2560) != Wallpaper.CacheKey("a.jpg", "m", m, 4, 0));
        Check("cache key same cap is stable", Wallpaper.CacheKey("a.jpg", "m", m, 4, 2560) == Wallpaper.CacheKey("a.jpg", "m", m, 4, 2560));
    }

    static void TickRecoveryChecks()
    {
        Console.WriteLine("Tick failure recovery:");
        Check("a failed tick while opening or closing hides the overview", OverlayWindow.NeedsHideAfterTickFailure(OverlayWindow.State.Opening) && OverlayWindow.NeedsHideAfterTickFailure(OverlayWindow.State.Closing));
        Check("open (still usable) and hidden (nothing to hide) are left alone", !OverlayWindow.NeedsHideAfterTickFailure(OverlayWindow.State.Open) && !OverlayWindow.NeedsHideAfterTickFailure(OverlayWindow.State.Hidden));
    }

    static void DpiRectChecks()
    {
        Console.WriteLine("DPI change rect:");
        var a = new RECT { Left = 10, Top = 20, Right = 1930, Bottom = 1100 };
        var b = a; b.Right += 1;
        Check("equal rects are the same, any difference is not", WantedRect.SameRect(a, a) && !WantedRect.SameRect(a, b));
        Check("a DPI suggestion is overwritten when a rect was asked for, left alone when not", WantedRect.ShouldRewrite(a) && !WantedRect.ShouldRewrite(null));
        Check("re-apply when the window is not where it was asked to be", WantedRect.NeedsReapply(a, b));
        Check("no re-apply when it is, or when no rect was asked for", !WantedRect.NeedsReapply(a, a) && !WantedRect.NeedsReapply(null, b));
    }

    static void MinimizedPlacementChecks()
    {
        Console.WriteLine("Minimized window position:");
        RECT R(int l, int t, int r, int b) => new RECT { Left = l, Top = t, Right = r, Bottom = b };
        bool Eq(RECT x, RECT y) => x.Left == y.Left && x.Top == y.Top && x.Right == y.Right && x.Bottom == y.Bottom;
        var mon = R(0, 0, 1920, 1080);
        var n = R(100, 200, 900, 700);
        Check("top bar of 48 px: moved down by 48", Eq(WindowEnumerator.PlacementToScreen(n, mon, R(0, 48, 1920, 1080), false), R(100, 248, 900, 748)));
        Check("taskbar on the left (60 px): moved right by 60", Eq(WindowEnumerator.PlacementToScreen(n, mon, R(60, 0, 1920, 1080), false), R(160, 200, 960, 700)));
        var mon2 = R(1920, 0, 3840, 1080);
        Check("second monitor: only the work-area inset counts, not the monitor position", Eq(WindowEnumerator.PlacementToScreen(R(100, 200, 900, 700), mon2, R(1920, 48, 3840, 1080), false), R(100, 248, 900, 748)));
        Check("tool window: already in screen coordinates, unchanged", Eq(WindowEnumerator.PlacementToScreen(n, mon, R(0, 48, 1920, 1080), true), n));
    }
}
