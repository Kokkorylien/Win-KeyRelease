using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using KeyRelease;

internal static class KeyReleaseTests
{
    private static int checks;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        checks++;
    }
    private static bool Contains(TimedKey[] due, ushort key)
    {
        if (due == null) return false;
        foreach (var item in due) if (item.Key == key) return true;
        return false;
    }
    private static void Main()
    {
        try { Run(); }
        catch (Exception error)
        {
            for (Exception item = error; item != null; item = item.InnerException)
                Console.WriteLine(item.GetType().Name + ": " + item.Message);
            Environment.Exit(1);
        }
    }
    private static void Run()
    {
        var defaults = new MonitorSettings();
        Check(defaults.Enabled && defaults.AllKeys && defaults.Seconds == 15 && !defaults.FloatingButton,
            "Default must monitor all keyboard keys at 15 seconds in the tray.");
        var down = new HashSet<ushort>();
        Func<ushort, bool> read = delegate(ushort key) { return down.Contains(key); };
        var tracker = new HoldTracker(new KeyRule[] { new KeyRule(0x41, 15), new KeyRule(0x42, 15), new KeyRule(0xA5, 15) });
        down.Add(0x41); down.Add(0xA5);
        Check(tracker.Sample(0, read) == null, "Initial down must start timing.");
        down.Add(0x42);
        Check(tracker.Sample(10, read) == null, "A second key must have its own start time.");
        Check(tracker.Sample(14.99, read) == null, "Must not release before 15 seconds.");
        var due = tracker.Sample(15, read);
        Check(due != null && due.Length == 2 && Contains(due, 0x41) && Contains(due, 0xA5) && !Contains(due, 0x42),
            "At 15 seconds release only expired letter/modifier, not the newer key.");
        Check(tracker.Sample(15.25, read) == null, "Persistent input must not cause release every tick.");
        due = tracker.Sample(25, read);
        Check(due != null && due.Length == 1 && due[0].Key == 0x42, "Independent key must expire on its own deadline.");
        tracker = new HoldTracker(new KeyRule[] { new KeyRule(0x41, 15) });
        tracker.Sample(100, read);
        down.Remove(0x41); tracker.Sample(114, read);
        down.Add(0x41); tracker.Sample(114.5, read);
        Check(tracker.Sample(115, read) == null, "A real release/repress must clear the previous hold.");
        Check(tracker.Sample(129.49, read) == null, "Repressed key must get a full timeout.");
        Check(Contains(tracker.Sample(129.5, read), 0x41), "Repressed key must release at the new deadline.");
        tracker.Sample(140, read); tracker.Reset();
        tracker.Sample(154, read);
        Check(tracker.Sample(155, read) == null, "Pause/resume must clear stale hold time.");
        Check(Contains(tracker.Sample(169, read), 0x41), "Timing must restart after reset.");

        var perKey = new MonitorSettings();
        foreach (ushort key in new ushort[] { 0xA0, 0xA1, 0xA2, 0xA3 }) perKey.KeySeconds[key] = 0;
        perKey.KeySeconds[0x42] = 60;
        perKey.KeySeconds[0xA4] = 30;
        down.Clear();
        foreach (ushort key in new ushort[] { 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x41, 0x42 }) down.Add(key);
        var readKeys = new HashSet<ushort>();
        Func<ushort, bool> gameRead = delegate(ushort key) { readKeys.Add(key); return down.Contains(key); };
        tracker = new HoldTracker(perKey.Rules());
        tracker.Sample(0, gameRead);
        due = tracker.Sample(15, gameRead);
        Check(due != null && due.Length == 2 && Contains(due, 0x41) && Contains(due, 0xA5),
            "Only default-timeout keys should expire at 15 seconds.");
        down.Remove(0x41); down.Remove(0xA5);
        due = tracker.Sample(30, gameRead);
        Check(due != null && due.Length == 1 && Contains(due, 0xA4), "Left Alt custom 30 seconds must not affect right Alt.");
        down.Remove(0xA4);
        due = tracker.Sample(60, gameRead);
        Check(due != null && due.Length == 1 && Contains(due, 0x42), "Letter-specific 60 second timeout must be independent.");
        down.Remove(0x42);
        Check(tracker.Sample(600, gameRead) == null, "Excluded crouch/walk modifiers must not auto-release after a long hold.");
        foreach (ushort key in new ushort[] { 0xA0, 0xA1, 0xA2, 0xA3 })
            Check(!readKeys.Contains(key), "Excluded game key should not even be sampled: " + key);
        perKey.AllKeys = false;
        Check(perKey.TimeoutFor(0x41) == 0 && perKey.TimeoutFor(0x42) == 60,
            "Explicit per-key rules must take precedence over default scope.");
        perKey.KeySeconds.Remove(0x42);
        Check(perKey.TimeoutFor(0x42) == 0, "Restoring default must remove the explicit timeout.");
        perKey.AllKeys = true; perKey.Seconds = 25;
        Check(perKey.TimeoutFor(0x42) == 25 && perKey.TimeoutFor(0xA2) == 0 && perKey.TimeoutFor(0xA4) == 30,
            "Changing the default must preserve custom deadlines and exclusions.");
        var all = new HashSet<ushort>(KeyCatalog.All);
        foreach (ushort key in new ushort[] { 0x41, 0x30, 0x20, 0x25, 0x26, 0x27, 0x28, 0x87, 0xA5, 0x5B })
            Check(all.Contains(key), "Missing required keyboard key: " + key);
        foreach (ushort key in new ushort[] { 1, 2, 4, 5, 6, 16, 17, 18, 229, 231 })
            Check(!all.Contains(key), "Must exclude mouse/duplicate/transport values: " + key);
        var inputs = KeyCatalog.KeyUps(KeyCatalog.All);
        Check(inputs.Length == KeyCatalog.All.Length, "Release array size must match its explicit targets.");
        foreach (var input in inputs)
            Check(input.type == 1 && (input.data.keyboard.flags & 2) != 0, "Release must never generate key-down.");
        Check(Marshal.SizeOf(typeof(Native.INPUT)) == 40, "Win64 SendInput structure must be 40 bytes.");
        var navigation = KeyCatalog.KeyUps(new ushort[] { 0x27, 0xA3, 0xA5, 0x5B, 0x41 });
        for (int i = 0; i < 4; i++) Check((navigation[i].data.keyboard.flags & 1) != 0, "Extended-key bit missing.");
        Check((navigation[4].data.keyboard.flags & 1) == 0, "Letter must not be an extended key.");
        Console.WriteLine("PASS: per-key exclusions, separate timeouts, default inheritance, reset, key coverage and key-up-only output.");
    }
}
