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
        Assert(def.HighlightTopK == 1 && def.TopN == 4 && !def.ShowCombatExtraRows && def.ShowMapRoute && def.ScanIntervalMs == 50 && def.UiStyleVersion == 3,
            "Config default: streamlined clean UI + fast 50ms scan (HighlightTopK=1, TopN=4, ScanIntervalMs=50, UiStyleVersion=3)");

        string tmpLegacyCfg = Path.Combine(Path.GetTempPath(), $"sa_legacy_{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tmpLegacyCfg, "{\"highlight_top_k\": 3, \"top_n\": 8, \"show_combat_extra_rows\": true, \"scan_interval_ms\": 100}");
            Config migrated = Config.Load(tmpLegacyCfg);
            Assert(migrated.HighlightTopK == 1 && migrated.TopN == 4 && !migrated.ShowCombatExtraRows && migrated.ShowMapRoute && migrated.ScanIntervalMs == 50 && migrated.UiStyleVersion == 3,
                "Config.Load migrates untouched verbose UI & 100ms scan defaults to clean outline UI + 50ms scan");
            migrated.HighlightTopK = 2;
            migrated.ScanIntervalMs = 150;
            migrated.Save(tmpLegacyCfg);
            Config reloadedCustom = Config.Load(tmpLegacyCfg);
            Assert(reloadedCustom.HighlightTopK == 2 && reloadedCustom.ScanIntervalMs == 150, "Config.Load preserves custom user HighlightTopK and ScanIntervalMs after migration");

            File.WriteAllText(tmpLegacyCfg, "{\"ui_style_version\": 2, \"scan_interval_ms\": 100}");
            Config migratedV2 = Config.Load(tmpLegacyCfg);
            Assert(migratedV2.ScanIntervalMs == 50 && migratedV2.UiStyleVersion == 3, "Config.Load migrates v2.0.3 scan_interval_ms 100 -> 50");

            File.WriteAllText(tmpLegacyCfg, "{\"ui_style_version\": 2, \"scan_interval_ms\": 180}");
            Config keptCustomV2 = Config.Load(tmpLegacyCfg);
            Assert(keptCustomV2.ScanIntervalMs == 180 && keptCustomV2.UiStyleVersion == 3, "Config.Load preserves non-default custom scan_interval_ms across v2 -> v3 migration");
        }
        finally
        {
            if (File.Exists(tmpLegacyCfg)) File.Delete(tmpLegacyCfg);
        }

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

        // Multi-source CDN stale-cache immunity, compiled-build truth, and cache-buster URLs
        UpdateManifest? staleM = UpdateRules.ParseManifest("{\"build\":\"2026.12.20.5\",\"model_version\":\"v2-std6+dread1-fp16\"}");
        UpdateManifest? freshM = UpdateRules.ParseManifest("{\"build\":\"2026.12.20.8\",\"model_version\":\"v2-std6+dread1-fp16\"}");
        UpdateManifest? picked = UpdateRules.PickNewestManifest(new[] { staleM, null, freshM });
        Assert(picked != null && picked.Build == "2026.12.20.8", "PickNewestManifest chooses newest build even when stale CDN copy comes first");
        Assert(UpdateRules.ResolveEffectiveLocalBuild("2026.12.20.5", "2026.12.20.7") == "2026.12.20.5",
            "ResolveEffectiveLocalBuild trusts compiled DLL build so an ahead version_v2.json never blinds updater");
        Assert(UpdateRules.WithCacheBuster("https://example.com/v.json", 123) == "https://example.com/v.json?t=123"
            && UpdateRules.WithCacheBuster("https://example.com/v.json?a=1", 123) == "https://example.com/v.json?a=1&t=123",
            "WithCacheBuster appends ?t= or &t= cleanly");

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

        // 6. Co-op ally setup-card detection (Vulnerable / Weak / Ally-Block), deadlock guard & wait budget
        var allyWithBash = new CoopAllyHandSnapshot("IRONCLAD", "铁甲战士", IsAlive: true, EndedTurn: false, Energy: 2,
            new[] { new CoopCardBrief("BASH", "痛击", Cost: 2, CostsX: false) });
        var allyLowEnergy = new CoopAllyHandSnapshot("IRONCLAD", "铁甲战士", IsAlive: true, EndedTurn: false, Energy: 1,
            new[] { new CoopCardBrief("BASH", "痛击", Cost: 2, CostsX: false) });
        var allyEnded = new CoopAllyHandSnapshot("IRONCLAD", "铁甲战士", IsAlive: true, EndedTurn: true, Energy: 3,
            new[] { new CoopCardBrief("BASH", "痛击", Cost: 2, CostsX: false) });
        var allyWeakAndIntercept = new CoopAllyHandSnapshot("SILENT", "静默猎手", IsAlive: true, EndedTurn: false, Energy: 2,
            new[] { new CoopCardBrief("LEG_SWEEP", "扫腿", Cost: 2, CostsX: false), new CoopCardBrief("INTERCEPT", "拦截", Cost: 1, CostsX: false) });

        CoopAllyWaitHint? wVuln = CoopCoordinationRules.EvaluateAllyWait(
            ourCardIsAttack: true, ourCardBlocks: false, ourCardId: "STRIKE_SILENT",
            allAliveEnemiesVulnerable: false, allAliveEnemiesWeak: false, new[] { allyWithBash });
        Assert(wVuln != null && wVuln.Kind == CoopWaitKind.VulnerableBeforeAttack && wVuln.CardId == "BASH" && wVuln.MaxMs == 2500,
            "Co-op wait: holds our Attack when active teammate can afford BASH (Vulnerable)");
        Assert(CoopCoordinationRules.FormatWaitBanner(wVuln!, zh: true).Contains("铁甲战士") && CoopCoordinationRules.FormatWaitBanner(wVuln!, zh: true).Contains("痛击"),
            "Co-op wait banner formats Chinese teammate & card name");

        Assert(CoopCoordinationRules.EvaluateAllyWait(true, false, "STRIKE", allAliveEnemiesVulnerable: true, allAliveEnemiesWeak: false, new[] { allyWithBash }) == null,
            "Co-op wait: does NOT hold when all alive enemies are already Vulnerable");
        Assert(CoopCoordinationRules.EvaluateAllyWait(true, false, "BASH", allAliveEnemiesVulnerable: false, allAliveEnemiesWeak: false, new[] { allyWithBash }) == null,
            "Co-op wait: deadlock guard does NOT hold our own Vulnerable card");
        Assert(CoopCoordinationRules.EvaluateAllyWait(true, false, "STRIKE", false, false, new[] { allyLowEnergy }) == null,
            "Co-op wait: ignores teammate Vulnerable card they cannot afford");
        Assert(CoopCoordinationRules.EvaluateAllyWait(true, false, "STRIKE", false, false, new[] { allyEnded }) == null,
            "Co-op wait: ignores teammate who already ended turn");

        CoopAllyWaitHint? wWeak = CoopCoordinationRules.EvaluateAllyWait(
            ourCardIsAttack: false, ourCardBlocks: true, ourCardId: "DEFEND",
            allAliveEnemiesVulnerable: false, allAliveEnemiesWeak: false, new[] { allyWeakAndIntercept });
        Assert(wWeak != null && wWeak.Kind == CoopWaitKind.WeakBeforeBlock && wWeak.CardId == "LEG_SWEEP",
            "Co-op wait: holds our Block when active teammate can afford Weak");

        CoopAllyWaitHint? wIntercept = CoopCoordinationRules.EvaluateAllyWait(
            ourCardIsAttack: false, ourCardBlocks: true, ourCardId: "DEFEND",
            allAliveEnemiesVulnerable: false, allAliveEnemiesWeak: true, new[] { allyWeakAndIntercept });
        Assert(wIntercept != null && wIntercept.Kind == CoopWaitKind.AllyBlockBeforeBlock && wIntercept.CardId == "INTERCEPT",
            "Co-op wait: holds our Block when active teammate can afford INTERCEPT (even if enemy already Weak)");

        var budget = new CoopWaitBudget();
        Assert(budget.TryAllocate(1, 2500) == 2500 && budget.TryAllocate(1, 2500) == 2500 && budget.TryAllocate(1, 2500) == 1000 && budget.TryAllocate(1, 2500) == 0,
            "CoopWaitBudget caps per-round hold at 6000 ms");
        Assert(budget.TryAllocate(2, 2500) == 2500, "CoopWaitBudget resets cleanly on next round");

        // 7. Co-op teammate lethal/heavy danger summary
        var summary = CoopCoordinationRules.EvaluateTeamSummary(new[]
        {
            new CoopAllyVitalSnapshot("SILENT", "静默猎手", IsAlive: true, EndedTurn: false, Hp: 18, MaxHp: 70, Block: 5, IncomingDamage: 25),
            new CoopAllyVitalSnapshot("IRONCLAD", "铁甲战士", IsAlive: true, EndedTurn: true, Hp: 60, MaxHp: 80, Block: 20, IncomingDamage: 25),
        }, zh: true);
        Assert(summary.HasLethalDanger && summary.LivingAllies == 2 && summary.ActiveAllies == 1 && summary.DangerAlerts.Count == 1,
            "EvaluateTeamSummary flags lethal ally danger & accurate active/living counts");

        // 8. TravelGuard 120s stuck-flag timeout
        var tg = new TravelGuard();
        Assert(tg.Suppress(true, 3, 1000) && tg.Suppress(true, 3, 120_999) && !tg.JustGaveUp, "TravelGuard suppresses normal travel < 120s");
        Assert(!tg.Suppress(true, 3, 121_000) && tg.JustGaveUp, "TravelGuard releases stuck travel >= 120s");
        Assert(tg.Suppress(true, 4, 125_000) && !tg.JustGaveUp, "TravelGuard re-arms cleanly on next map move");

        // 9. Co-op transient busy vs terminal state classification
        Assert(CoopCoordinationRules.IsTransientCoopBusyNote("ExecutorRunning")
            && CoopCoordinationRules.IsTransientCoopBusyNote("QueueNotEmpty")
            && CoopCoordinationRules.IsTransientCoopBusyNote("ExecutingEffect"),
            "IsTransientCoopBusyNote keeps highlights during transient teammate animations");
        Assert(!CoopCoordinationRules.IsTransientCoopBusyNote("ReadyToEndTurn")
            && !CoopCoordinationRules.IsTransientCoopBusyNote("Dead")
            && !CoopCoordinationRules.IsTransientCoopBusyNote("EnemySide")
            && !CoopCoordinationRules.IsTransientCoopBusyNote("waiting for teammates' map vote"),
            "IsTransientCoopBusyNote clears highlights immediately on ReadyToEndTurn / Dead / EnemySide / vote waits");
        Assert(CoopCoordinationRules.BusyGraceMsForPlayers(2) == 500.0 && CoopCoordinationRules.BusyGraceMsForPlayers(4) == 650.0,
            "Adaptive co-op anti-flicker grace: 500ms (2P) / 650ms (3-4P)");

        // 9b. Co-op EndTurn teammate grace + live vote/end-turn formatters (v2.0.11)
        CoopAllyWaitHint? wEndTurn = CoopCoordinationRules.EvaluateEndTurnAllyWait(new[] { allyWithBash });
        Assert(wEndTurn != null && wEndTurn.Kind == CoopWaitKind.AllyActiveBeforeEndTurn && wEndTurn.MaxMs == CoopCoordinationRules.EndTurnHoldMs,
            "EvaluateEndTurnAllyWait holds EndTurn briefly when active teammate holds affordable setup card");
        Assert(CoopCoordinationRules.FormatWaitBanner(wEndTurn!, zh: true).Contains("结束回合"),
            "FormatWaitBanner describes EndTurn co-op grace in Chinese");
        Assert(CoopCoordinationRules.EvaluateEndTurnAllyWait(new[] { allyLowEnergy }) == null
            && CoopCoordinationRules.EvaluateEndTurnAllyWait(new[] { allyEnded }) == null,
            "EvaluateEndTurnAllyWait ignores low-energy or already-ended teammates");
        string voteWaitZh = CoopCoordinationRules.FormatCoopVoteSummary(
            "地图投票", "map vote", 1, 2, new[] { "静默猎手" }, new[] { "铁甲战士:精英(4,2)" }, waitingForOthers: true, zh: true);
        Assert(voteWaitZh.Contains("1/2") && voteWaitZh.Contains("铁甲战士:精英(4,2)") && voteWaitZh.Contains("静默猎手"),
            "FormatCoopVoteSummary renders vote count, teammate pick, and pending name");
        string endWaitZh = CoopCoordinationRules.FormatCoopEndTurnWaiting(1, 2, new[] { "静默猎手(2费)" }, zh: true);
        Assert(endWaitZh.Contains("1/2") && endWaitZh.Contains("静默猎手(2费)"),
            "FormatCoopEndTurnWaiting renders ended ratio and active teammate remaining energy");

        // 10. Steam Deck / controller hover-focus hygiene guard & progressive client reconnect backoff
        Assert(!UiHygieneRules.ShouldRunHoverHygiene(inRun: false, isGameOver: false, combatOnly: false, inCombat: false, usingControllerNav: false, modalOrCapstoneOpen: false),
            "UiHygieneRules: NEVER runs on Main Menu (prevents Steam Deck clicking & unselectable menu)");
        Assert(!UiHygieneRules.ShouldRunHoverHygiene(inRun: true, isGameOver: true, combatOnly: false, inCombat: false, usingControllerNav: false, modalOrCapstoneOpen: false),
            "UiHygieneRules: NEVER runs on Game Over screen");
        Assert(!UiHygieneRules.ShouldRunHoverHygiene(inRun: true, isGameOver: false, combatOnly: false, inCombat: true, usingControllerNav: true, modalOrCapstoneOpen: false),
            "UiHygieneRules: NEVER runs when Steam Deck / controller directional navigation is active");
        Assert(!UiHygieneRules.ShouldRunHoverHygiene(inRun: true, isGameOver: false, combatOnly: false, inCombat: true, usingControllerNav: false, modalOrCapstoneOpen: true),
            "UiHygieneRules: NEVER runs while Pause/Settings/Modal/Capstone overlay is open");
        Assert(!UiHygieneRules.ShouldRunHoverHygiene(inRun: true, isGameOver: false, combatOnly: true, inCombat: false, usingControllerNav: false, modalOrCapstoneOpen: false),
            "UiHygieneRules: NEVER runs outside combat during Fight (CombatOnly) mode");
        Assert(UiHygieneRules.ShouldRunHoverHygiene(inRun: true, isGameOver: false, combatOnly: true, inCombat: true, usingControllerNav: false, modalOrCapstoneOpen: false),
            "UiHygieneRules: runs in combat during Fight mode with mouse input");
        Assert(UiHygieneRules.ShouldRunHoverHygiene(inRun: true, isGameOver: false, combatOnly: false, inCombat: false, usingControllerNav: false, modalOrCapstoneOpen: false),
            "UiHygieneRules: runs during active run in full Auto mode with mouse input");
        Assert(!UiHygieneRules.ShouldReleaseGuiFocus(requestedReleaseFocus: true, usingControllerNav: true)
            && UiHygieneRules.ShouldReleaseGuiFocus(requestedReleaseFocus: true, usingControllerNav: false)
            && !UiHygieneRules.ShouldReleaseGuiFocus(requestedReleaseFocus: false, usingControllerNav: false),
            "UiHygieneRules.ShouldReleaseGuiFocus blocks GuiReleaseFocus under controller navigation");
        Assert(UiHygieneRules.NextReconnectBackoffMs(1) == 200
            && UiHygieneRules.NextReconnectBackoffMs(2) == 400
            && UiHygieneRules.NextReconnectBackoffMs(3) == 800
            && UiHygieneRules.NextReconnectBackoffMs(4) == 1500
            && UiHygieneRules.NextReconnectBackoffMs(9) == 1500,
            "UiHygieneRules.NextReconnectBackoffMs steps 200 -> 400 -> 800 -> 1500ms");
        Assert(UiHygieneRules.ComputeNextScanIntervalMs(50, settledIdleTicks: 0, inActiveRun: true, autoPlayEnabled: false) == 50
            && UiHygieneRules.ComputeNextScanIntervalMs(50, settledIdleTicks: 10, inActiveRun: true, autoPlayEnabled: false) == 50
            && UiHygieneRules.ComputeNextScanIntervalMs(50, settledIdleTicks: 2, inActiveRun: false, autoPlayEnabled: false) == 50
            && UiHygieneRules.ComputeNextScanIntervalMs(50, settledIdleTicks: 3, inActiveRun: false, autoPlayEnabled: false) == 150
            && UiHygieneRules.ComputeNextScanIntervalMs(50, settledIdleTicks: 10, inActiveRun: false, autoPlayEnabled: true) == 50
            && UiHygieneRules.ComputeNextScanIntervalMs(250, settledIdleTicks: 10, inActiveRun: false, autoPlayEnabled: false) == 250,
            "UiHygieneRules.ComputeNextScanIntervalMs stays at full 50ms during active runs and relaxes only on Main Menu");

        // 11. Rotated hand-fan card highlight geometry (OBB vs AABB + top-edge normal badge placement)
        OrientedBox2D upright = HighlightGeometry.FromCorners(100, 200, 300, 200, 100, 500, 300, 500);
        Assert(upright.IsValid && upright.IsOriented && !upright.HasTilt
            && MathF.Abs(upright.Width - 200f) < 1e-3f && MathF.Abs(upright.Height - 300f) < 1e-3f
            && MathF.Abs(upright.CenterX - 200f) < 1e-3f && MathF.Abs(upright.CenterY - 350f) < 1e-3f,
            "HighlightGeometry: upright rect keeps exact size/center with HasTilt=false");

        static OrientedBox2D MakeTiltedCard(float cx, float cy, float w, float h, float deg)
        {
            float rad = deg * MathF.PI / 180f;
            float c = MathF.Cos(rad), s = MathF.Sin(rad);
            (float X, float Y) Rot(float lx, float ly) => (cx + lx * c - ly * s, cy + lx * s + ly * c);
            var tl = Rot(-w * 0.5f, -h * 0.5f);
            var tr = Rot(+w * 0.5f, -h * 0.5f);
            var bl = Rot(-w * 0.5f, +h * 0.5f);
            var br = Rot(+w * 0.5f, +h * 0.5f);
            return HighlightGeometry.FromCorners(tl.X, tl.Y, tr.X, tr.Y, bl.X, bl.Y, br.X, br.Y);
        }

        OrientedBox2D leftFan = MakeTiltedCard(400f, 900f, 240f, 340f, -14f);
        Assert(leftFan.IsValid && leftFan.HasTilt
            && MathF.Abs(leftFan.Width - 240f) < 0.05f && MathF.Abs(leftFan.Height - 340f) < 0.05f
            && MathF.Abs(leftFan.AngleRad - (-14f * MathF.PI / 180f)) < 1e-4f
            && leftFan.AabbW > leftFan.Width + 40f,
            "HighlightGeometry: left-fanned (-14 deg) hand card keeps exact card size & angle without AABB bloat");
        var leftBadge = HighlightGeometry.PlaceCompactBadge(leftFan, 80f, 24f, 10f, 1920f, 1080f);
        Assert(leftBadge.X + 40f < leftFan.CenterX - 30f && leftBadge.Y < leftFan.TopMidY,
            "HighlightGeometry: left-fanned badge anchors above tilted card's actual top-left edge");

        OrientedBox2D rightFan = MakeTiltedCard(1500f, 900f, 240f, 340f, +14f);
        Assert(rightFan.IsValid && rightFan.HasTilt
            && MathF.Abs(rightFan.AngleRad - (+14f * MathF.PI / 180f)) < 1e-4f,
            "HighlightGeometry: right-fanned (+14 deg) hand card preserves +14 deg tilt");
        var rightBadge = HighlightGeometry.PlaceCompactBadge(rightFan, 80f, 24f, 10f, 1920f, 1080f);
        Assert(rightBadge.X + 40f > rightFan.CenterX + 30f && rightBadge.Y < rightFan.TopMidY,
            "HighlightGeometry: right-fanned badge anchors above tilted card's actual top-right edge");

        OrientedBox2D topClip = HighlightGeometry.FromCorners(100, 4, 200, 4, 100, 104, 200, 104);
        var flippedBadge = HighlightGeometry.PlaceCompactBadge(topClip, 80f, 24f, 10f, 1920f, 1080f);
        Assert(flippedBadge.Y > topClip.BotMidY,
            "HighlightGeometry: flips badge cleanly below target when top edge is near screen top");

        OrientedBox2D sheared = HighlightGeometry.FromCorners(100, 100, 300, 100, 180, 300, 380, 300);
        Assert(sheared.IsValid && !sheared.IsOriented && !sheared.HasTilt,
            "HighlightGeometry: non-orthogonal sheared quad safely falls back to AABB");

        // 12. GamepadChordTracker rising-edge & modifier-release semantics
        var chords = new GamepadChordTracker();
        Assert(!chords.RisingChord(2, modifierHeld: false, buttonDown: true), "GamepadChordTracker: ignores button without L3 modifier");
        Assert(chords.RisingChord(2, modifierHeld: true, buttonDown: true), "GamepadChordTracker: fires once on rising edge when L3 + button pressed");
        Assert(!chords.RisingChord(2, modifierHeld: true, buttonDown: true), "GamepadChordTracker: does not repeat while held");
        Assert(!chords.RisingChord(2, modifierHeld: true, buttonDown: false), "GamepadChordTracker: resets button latch on release");
        Assert(chords.RisingChord(2, modifierHeld: true, buttonDown: true), "GamepadChordTracker: fires again on second tap while L3 still held");
        chords.Reset();
        Assert(chords.RisingChord(2, modifierHeld: true, buttonDown: true), "GamepadChordTracker: Reset() cleanly clears latches on L3 release");

        // 13. Multi-seat RunContext screen & status bit rules (obs erratum H5: eliminates single-seat NotSupportedException)
        Assert(CoopSeatStateRules.ComputeSeatScreenKindCode(inCombat: true, hasOpenRewards: true, actReady: false, mapOpenOrVoted: false, roomKindCode: CoopSeatStateRules.ScreenEvent) == CoopSeatStateRules.ScreenCombat,
            "CoopSeatStateRules: combat takes top priority over rewards/room");
        Assert(CoopSeatStateRules.ComputeSeatScreenKindCode(inCombat: false, hasOpenRewards: true, actReady: true, mapOpenOrVoted: true, roomKindCode: CoopSeatStateRules.ScreenShop) == CoopSeatStateRules.ScreenReward,
            "CoopSeatStateRules: open rewards screen reported ahead of actReady/map/room");
        Assert(CoopSeatStateRules.ComputeSeatScreenKindCode(inCombat: false, hasOpenRewards: false, actReady: true, mapOpenOrVoted: true, roomKindCode: CoopSeatStateRules.ScreenEvent) == CoopSeatStateRules.ScreenNone,
            "CoopSeatStateRules: actReady seat reports ScreenNone while waiting for teammates");
        Assert(CoopSeatStateRules.ComputeSeatScreenKindCode(inCombat: false, hasOpenRewards: false, actReady: false, mapOpenOrVoted: true, roomKindCode: CoopSeatStateRules.ScreenShop) == CoopSeatStateRules.ScreenMap,
            "CoopSeatStateRules: map open or voted reports ScreenMap");
        Assert(CoopSeatStateRules.ComputeSeatScreenKindCode(inCombat: false, hasOpenRewards: false, actReady: false, mapOpenOrVoted: false, roomKindCode: CoopSeatStateRules.ScreenRest) == CoopSeatStateRules.ScreenRest,
            "CoopSeatStateRules: falls back cleanly to room screen kind");
        int mapVoteBits = CoopSeatStateRules.ComputeSeatStatusBits(proceededToMap: false, votedMap: true, actReady: false, votedSharedEvent: false, votedTreasure: false, restDone: false);
        Assert(mapVoteBits == (CoopSeatStateRules.BitProceeded | CoopSeatStateRules.BitVotedMap),
            "CoopSeatStateRules: VotedMap automatically implies Proceeded bit");
        int fullBits = CoopSeatStateRules.ComputeSeatStatusBits(proceededToMap: true, votedMap: true, actReady: true, votedSharedEvent: true, votedTreasure: true, restDone: true);
        Assert(fullBits == 0x3F,
            "CoopSeatStateRules: all 6 H5 SeatStatus bits map cleanly to bits 0..5 (0x3F)");

        // 14. Zero-mouse gamepad quick-update state machine (L3 + LT)
        Assert(UpdateRules.DecideQuickUpdateAction(checking: false, downloading: false, appliedWaitingRestart: true, hasAvailablePlan: true, modalVisible: true)
            == UpdateRules.QuickUpdateAction.QuitToApplyRestart,
            "QuickUpdate: applied & waiting restart -> QuitToApplyRestart on next L3+LT");
        Assert(UpdateRules.DecideQuickUpdateAction(checking: false, downloading: true, appliedWaitingRestart: false, hasAvailablePlan: true, modalVisible: true)
            == UpdateRules.QuickUpdateAction.ToggleModalWhileBusy,
            "QuickUpdate: downloading -> ToggleModalWhileBusy without interrupting transfer");
        Assert(UpdateRules.DecideQuickUpdateAction(checking: true, downloading: false, appliedWaitingRestart: false, hasAvailablePlan: false, modalVisible: false)
            == UpdateRules.QuickUpdateAction.AttachAutoApplyAndShowModal,
            "QuickUpdate: checking in flight -> AttachAutoApplyAndShowModal");
        Assert(UpdateRules.DecideQuickUpdateAction(checking: false, downloading: false, appliedWaitingRestart: false, hasAvailablePlan: true, modalVisible: false)
            == UpdateRules.QuickUpdateAction.StartDownloadNow,
            "QuickUpdate: update already discovered -> StartDownloadNow immediately without mouse click");
        Assert(UpdateRules.DecideQuickUpdateAction(checking: false, downloading: false, appliedWaitingRestart: false, hasAvailablePlan: false, modalVisible: true)
            == UpdateRules.QuickUpdateAction.CloseModalUpToDate,
            "QuickUpdate: up-to-date modal open -> CloseModalUpToDate cleanly");
        Assert(UpdateRules.DecideQuickUpdateAction(checking: false, downloading: false, appliedWaitingRestart: false, hasAvailablePlan: false, modalVisible: false)
            == UpdateRules.QuickUpdateAction.StartCheckAndAutoApply,
            "QuickUpdate: idle & no plan -> StartCheckAndAutoApply");

        // 15. Win-Rate Attribution popup formatting, right/left viewport clamping, and hover/chord dismissal rules (v2.0.12)
        Assert(WinRateExplainRules.FormatDeltaPercent(0.124, 0.72) == "+12.4%"
            && WinRateExplainRules.FormatDeltaPercent(-0.046, -0.31) == "-4.6%"
            && WinRateExplainRules.FormatDeltaPercent(0.0001, 0.12) == "+<0.1%"
            && WinRateExplainRules.FormatDeltaPercent(-0.0001, -0.12) == "-<0.1%",
            "WinRateExplainRules.FormatDeltaPercent formats signed deltas and saturated extreme win-rate shifts");
        Assert(WinRateExplainRules.FormatFactorLabel("card", "幽魂形态", upgraded: 1, count: 1, val: 0, maxVal: 0, zh: true) == "幽魂形态+"
            && WinRateExplainRules.FormatFactorLabel("card", "打击", upgraded: 0, count: 4, val: 0, maxVal: 0, zh: true) == "打击 ×4"
            && WinRateExplainRules.FormatFactorLabel("hp", "HP", upgraded: 0, count: 1, val: 21, maxVal: 70, zh: true) == "当前血量 21/70"
            && WinRateExplainRules.FormatFactorLabel("gold", "GOLD", upgraded: 0, count: 1, val: 420, maxVal: 0, zh: true) == "金币储备 420金",
            "WinRateExplainRules.FormatFactorLabel formats cards (+upgrade/copies), HP, and Gold cleanly");
        Assert(WinRateExplainRules.HumanizeCanonicalId("SNECKO_EYE") == "Snecko Eye"
            && WinRateExplainRules.HumanizeCanonicalId("ACCURACY_POWER") == "Accuracy",
            "WinRateExplainRules.HumanizeCanonicalId cleanly formats fallback IDs");
        var topRightPos = WinRateExplainRules.ComputePopupPosition(
            anchorLeft: 1700, anchorTop: 10, anchorRight: 1890, anchorBottom: 80,
            popupW: 380, popupH: 300, viewportW: 1920, viewportH: 1080, alignRight: true);
        Assert(MathF.Abs(topRightPos.X - 1510f) < 1e-3f && MathF.Abs(topRightPos.Y - 88f) < 1e-3f,
            "WinRateExplainRules: right-aligned popup sits directly under top-right win-rate without clipping");
        var bottomFlipPos = WinRateExplainRules.ComputePopupPosition(
            anchorLeft: 20, anchorTop: 950, anchorRight: 160, anchorBottom: 990,
            popupW: 380, popupH: 300, viewportW: 1920, viewportH: 1080, alignRight: false);
        Assert(bottomFlipPos.Y < 950f && bottomFlipPos.Y >= 12f,
            "WinRateExplainRules: flips above anchor when near bottom of viewport");
        Assert(!WinRateExplainRules.ShouldDismissHover(overTrigger: true, overPopup: false, pinned: false, mouseAwayMs: 500)
            && !WinRateExplainRules.ShouldDismissHover(overTrigger: false, overPopup: true, pinned: false, mouseAwayMs: 500)
            && !WinRateExplainRules.ShouldDismissHover(overTrigger: false, overPopup: false, pinned: true, mouseAwayMs: 5000)
            && !WinRateExplainRules.ShouldDismissHover(overTrigger: false, overPopup: false, pinned: false, mouseAwayMs: 100)
            && WinRateExplainRules.ShouldDismissHover(overTrigger: false, overPopup: false, pinned: false, mouseAwayMs: 180),
            "WinRateExplainRules.ShouldDismissHover respects click/L3+B pin, popup hover bridge, and 180ms grace");
        Assert(WinRateExplainRules.DecideClickAction(popupVisible: false, sameAnchor: false, currentlyPinned: false) == WinRateExplainRules.ExplainClickAction.OpenPinned
            && WinRateExplainRules.DecideClickAction(popupVisible: true, sameAnchor: true, currentlyPinned: false) == WinRateExplainRules.ExplainClickAction.PromoteHoverToPinned
            && WinRateExplainRules.DecideClickAction(popupVisible: true, sameAnchor: true, currentlyPinned: true) == WinRateExplainRules.ExplainClickAction.Close
            && WinRateExplainRules.DecideClickAction(popupVisible: true, sameAnchor: false, currentlyPinned: true) == WinRateExplainRules.ExplainClickAction.OpenPinned,
            "WinRateExplainRules.DecideClickAction: click opens/promotes pinned, second click closes");
        Assert(!WinRateExplainRules.ShouldSchedulePinnedRefresh(strategyReplyLanded: false, msSinceReplyLanded: 1000)
            && !WinRateExplainRules.ShouldSchedulePinnedRefresh(strategyReplyLanded: true, msSinceReplyLanded: 200)
            && WinRateExplainRules.ShouldSchedulePinnedRefresh(strategyReplyLanded: true, msSinceReplyLanded: 450)
            && WinRateExplainRules.ShouldSchedulePinnedRefresh(strategyReplyLanded: true, msSinceReplyLanded: 0, debounceMs: 0.0),
            "WinRateExplainRules.ShouldSchedulePinnedRefresh supports 450ms settle and 0ms CPU pipeline");
        Assert(UiHygieneRules.ComputeNextScanIntervalMs(50, 0, inActiveRun: true, autoPlayEnabled: false, transitioning: true) == 20
            && UiHygieneRules.ComputeNextScanIntervalMs(50, 10, inActiveRun: true, autoPlayEnabled: false, transitioning: false) == 50
            && UiHygieneRules.ComputeNextScanIntervalMs(50, 10, inActiveRun: false, autoPlayEnabled: false, transitioning: false) == 150,
            "UiHygieneRules.ComputeNextScanIntervalMs uses 20ms transition fast-scan, 50ms active, 150ms idle menu");
        Assert(WinRateExplainRules.FormatKindTag("enemy_intent", zh: true) == "敌方"
            && WinRateExplainRules.FormatKindTag("enemy_power", zh: true) == "敌方"
            && WinRateExplainRules.FormatKindTag("orb", zh: true) == "充能"
            && WinRateExplainRules.FormatKindTag("stars", zh: true) == "星辉"
            && WinRateExplainRules.FormatKindTag("ally_hp", zh: true) == "队友"
            && WinRateExplainRules.FormatKindTag("max_energy", zh: true) == "局势"
            && WinRateExplainRules.FormatKindTag("block", zh: true) == "局势",
            "WinRateExplainRules.FormatKindTag covers all 12 enriched attribution kinds");
        Assert(WinRateExplainRules.FormatFactorLabel("enemy_intent", "ENEMY_INTENT", 0, 1, 36, 0, zh: true) == "敌方进攻意图 (36伤)"
            && WinRateExplainRules.FormatFactorLabel("enemy_power", "中毒", 0, 1, 18, 0, zh: true) == "敌方·中毒 (18)"
            && WinRateExplainRules.FormatFactorLabel("orb", "冰霜球", 0, 3, 0, 0, zh: true) == "冰霜球 ×3"
            && WinRateExplainRules.FormatFactorLabel("max_energy", "MAX_ENERGY", 0, 1, 4, 0, zh: true) == "能量上限 4费"
            && WinRateExplainRules.FormatFactorLabel("block", "BLOCK", 0, 1, 24, 0, zh: true) == "当前护甲 24"
            && WinRateExplainRules.FormatFactorLabel("stars", "STARS", 0, 1, 5, 0, zh: true) == "星辉储备 (5)"
            && WinRateExplainRules.FormatFactorLabel("ally_hp", "静默猎手", 0, 1, 14, 70, zh: true) == "队友·静默猎手 14/70"
            && WinRateExplainRules.FormatFactorLabel("ally_hp", "铁甲战士", 0, 1, 0, 80, zh: true) == "队友·铁甲战士 (已阵亡)"
            && WinRateExplainRules.FormatFactorLabel("card", "打击", 1, 2, 0, 0, zh: true, enchantName: "锐利") == "打击+ [锐利] ×2",
            "WinRateExplainRules.FormatFactorLabel formats enemy, orb, energy, block, stars, ally, and enchanted card labels");
        var richCtx = new WinRateExplainContext(Act: 2, Floor: 23, Ascension: 10, IsDread: true, InCombat: true,
            DeckCount: 26, UpgradeCount: 8, CurseCount: 1, RelicCount: 9, PotionCount: 2, IncomingDmg: 24, Seats: 2);
        string ctxLine = WinRateExplainRules.FormatContextSummary(richCtx, floorsPred: 49.2, hpPred: 0.84, zh: true);
        Assert(ctxLine.Contains("恐惧A10") && ctxLine.Contains("第2幕 23F") && ctxLine.Contains("牌26(升8)/咒1")
            && ctxLine.Contains("遗9 药2") && ctxLine.Contains("来伤24") && ctxLine.Contains("战后预期血 84%"),
            "WinRateExplainRules.FormatContextSummary renders compact run snapshot and combat predictions");
        string rollupLine = WinRateExplainRules.FormatCategoryRollup(new[]
        {
            new WinRateCategoryImpact("relic", 0.114, 0.8, 4),
            new WinRateCategoryImpact("enemy", -0.065, -0.5, 2),
        }, zh: true);
        Assert(rollupLine == "维度汇总：遗物 +11.4% · 敌方 -6.5%",
            "WinRateExplainRules.FormatCategoryRollup formats net category contributions cleanly");

        Console.WriteLine($"Result: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }
}
