using System;
using System.IO;
using SpireAdvisor;
using SpireAdvisor.Convenience;

internal static class ConvenienceTests
{
    private static int _passed;
    private static int _failed;

    private static void Assert(bool cond, string name)
    {
        if (cond)
        {
            _passed++;
            Console.WriteLine($"  [PASS] {name}");
        }
        else
        {
            _failed++;
            Console.Error.WriteLine($"  [FAIL] {name}");
        }
    }

    // Mirror pure speed/vfx/gamepad/coop logic extracted directly from source files (no Godot needed).
    private static double StepSpeed(double cur, int dir)
    {
        double[] stops = { 0.5, 1.0, 1.5, 2.0, 3.0, 4.0, 6.0, 8.0 };
        if (dir > 0)
        {
            foreach (double s in stops) if (s > cur + 0.05) return s;
            return stops[^1];
        }
        if (dir < 0)
        {
            for (int i = stops.Length - 1; i >= 0; i--) if (stops[i] < cur - 0.05) return stops[i];
            return stops[0];
        }
        return Math.Clamp(Math.Round(cur, 1), 0.1, 8.0);
    }

    public static int Main()
    {
        Console.WriteLine("=== SpireAdvisor v2.0.0 Unified Unit Tests ===");

        // 1. Config unified v2 defaults & round-trip serialization
        Config def = new Config();
        Assert(def.CoopEnabled, "Config default: CoopEnabled == true");
        Assert(def.AssistClickEnabled, "Config default: AssistClickEnabled == true");
        Assert(def.AutoplayResetSpeed1x, "Config default: AutoplayResetSpeed1x == true");
        Assert(!def.AutoplayEnabled && !def.AutoplayCombatOnly, "Config default: AutoPlay & CombatOnly OFF");
        Assert(def.VfxCapEnabled && def.GamepadChordsEnabled && def.AutoCheckUpdates, "Config default: VfxCap/Gamepad/AutoCheckUpdates ON");

        string tmpCfg = Path.Combine(Path.GetTempPath(), $"sa_test_{Guid.NewGuid():N}.json");
        try
        {
            def.AutoplayCombatOnly = true;
            def.AutoplayResetSpeed1x = false;
            def.CoopEnabled = false;
            def.VfxCapEnabled = false;
            def.GamepadChordsEnabled = false;
            def.AutoCheckUpdates = false;
            def.Save(tmpCfg);

            Config loaded = Config.Load(tmpCfg);
            Assert(loaded.AutoplayCombatOnly && !loaded.AutoplayResetSpeed1x && !loaded.CoopEnabled, "Config Save/Load preserves v2 convenience fields");
            Assert(!loaded.VfxCapEnabled && !loaded.GamepadChordsEnabled && !loaded.AutoCheckUpdates, "Config Save/Load preserves VfxCap/Gamepad/Updates");

            loaded.ResetSettingsToDefaults();
            Assert(!loaded.AutoplayCombatOnly && loaded.AutoplayResetSpeed1x && loaded.CoopEnabled, "ResetSettingsToDefaults restores v2 defaults");
            Assert(loaded.VfxCapEnabled && loaded.GamepadChordsEnabled && loaded.AutoCheckUpdates, "ResetSettingsToDefaults restores safety defaults");
        }
        finally
        {
            if (File.Exists(tmpCfg)) File.Delete(tmpCfg);
        }

        // 2. Speed ladder
        Assert(Math.Abs(StepSpeed(1.0, +1) - 1.5) < 1e-6, "Speed step up 1.0 -> 1.5");
        Assert(Math.Abs(StepSpeed(1.5, +1) - 2.0) < 1e-6, "Speed step up 1.5 -> 2.0");
        Assert(Math.Abs(StepSpeed(8.0, +1) - 8.0) < 1e-6, "Speed step up clamps at 8.0");
        Assert(Math.Abs(StepSpeed(0.5, -1) - 0.5) < 1e-6, "Speed step down clamps at 0.5");

        // 3. UpdateRules manifest parsing & build/model comparison
        Assert(UpdateRules.CompareBuild("2026.12.20.2", "2026.12.20.1") > 0, "CompareBuild numeric newer");
        Assert(UpdateRules.CompareBuild("2026.12.20.10", "2026.12.20.2") > 0, "CompareBuild 10 > 2");
        Assert(UpdateRules.CompareBuild("2026.12.20.1", "2026.12.20.1") == 0, "CompareBuild equal");
        Assert(UpdateRules.CompareBuild("2026.12.19.9", "2026.12.20.1") < 0, "CompareBuild older");

        string sampleJson = """
        {
          "build": "2026.12.21.1",
          "model_version": "v2-std6+dread2-fp16",
          "game_version": "v0.115.0",
          "summary_zh": "新增全 6 角色恐惧权重",
          "summary_en": "Added all 6 Dread weights",
          "release_url": "https://github.com/yuxixi311/STS2-AI-Advisor/releases/tag/v2.0.0-unified",
          "assets": {
            "mod_only": { "url": "https://example.com/mod.zip", "sha256": "aaaa", "size_mb": 3 },
            "full_fp16": { "url": "https://example.com/full.zip", "sha256": "bbbb", "size_mb": 340 }
          }
        }
        """;
        UpdateManifest? m = UpdateRules.ParseManifest(sampleJson);
        Assert(m != null && m.Build == "2026.12.21.1" && m.ModelVersion == "v2-std6+dread2-fp16", "ParseManifest parses valid JSON");
        Assert(m?.ModOnly?.SizeMb == 3 && m?.FullFp16?.SizeMb == 340, "ParseManifest parses both mod_only and full_fp16 assets");
        Assert(UpdateRules.ParseManifest("not json") == null, "ParseManifest rejects malformed JSON");

        // Same model version + newer build -> selects lightweight mod_only (~3 MB)!
        UpdatePlan? modOnlyPlan = UpdateRules.Evaluate("2026.12.20.1", "v2-std6+dread2-fp16", m, isLinux: false);
        Assert(modOnlyPlan != null && !modOnlyPlan.IsFullPackage && modOnlyPlan.Asset?.Url == "https://example.com/mod.zip",
            "Evaluate picks lightweight mod_only when only build changed");

        // Newer model version -> selects full_fp16!
        UpdatePlan? fullPlan = UpdateRules.Evaluate("2026.12.21.1", "v2-std6+dread1-fp16", m, isLinux: true);
        Assert(fullPlan != null && fullPlan.IsFullPackage && fullPlan.ModelsChanged && fullPlan.Asset?.Url == "https://example.com/full.zip",
            "Evaluate picks full_fp16 when model_version changed (even if build unchanged)");

        // Both up-to-date -> null (no update)
        UpdatePlan? noPlan = UpdateRules.Evaluate("2026.12.21.1", "v2-std6+dread2-fp16", m, isLinux: false);
        Assert(noPlan == null, "Evaluate returns null when build and models are current");

        // 4. Zip-slip protection & config preservation
        string dstRoot = Path.Combine(Path.GetTempPath(), "sa_zip_test");
        Assert(UpdateRules.IsSafeZipEntryPath("mods/SpireAdvisor/SpireAdvisor.dll", dstRoot), "Zip-slip allows normal relative path");
        Assert(!UpdateRules.IsSafeZipEntryPath("../../Windows/evil.dll", dstRoot), "Zip-slip blocks parent directory traversal");
        Assert(!UpdateRules.IsSafeZipEntryPath("/etc/passwd", dstRoot), "Zip-slip blocks absolute Unix path");
        Assert(UpdateRules.ShouldPreserveFile("SpireAdvisor.config.json"), "ShouldPreserveFile protects SpireAdvisor.config.json");
        Assert(!UpdateRules.ShouldPreserveFile("SpireAdvisor.dll"), "ShouldPreserveFile allows updating SpireAdvisor.dll");

        // 5. Detached Windows PowerShell apply script generation
        string ps = UpdateRules.BuildWindowsApplyScript(
            12345, @"C:\tmp\stage\mod", @"D:\Game\mods\SpireAdvisor",
            @"C:\tmp\stage\models", @"C:\Users\u\AppData\Local\SpireAdvisor\models",
            @"C:\tmp\stage\version_v2.json", @"C:\tmp\stage");
        Assert(ps.Contains("$gamePid = 12345") && ps.Contains("SpireAdvisor.config.json") && ps.Contains("steam://rungameid/2868840"),
            "BuildWindowsApplyScript waits for PID, preserves config, and relaunches via Steam");

        Console.WriteLine($"Result: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }
}
