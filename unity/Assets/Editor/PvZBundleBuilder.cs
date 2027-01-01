using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace PvZRip.Editor
{
    public static class PvZBundleBuilder
    {
        // Convenience entry point for -batchmode -executeMethod invocation.
        public static void BuildRipTestBundle()
        {
            BuildBundle(
                "pvzriptestbundle",
                "Assets/plantrip/bonkchoy_repro/models/default/plant/bonkchoy_repro.prefab",
                "Assets/plantrip/bonkchoy_repro/sounds",
                "D:/PvZ2RipTest/bundles");
            EditorApplication.Exit(0);
        }

        // Re-packs finished bundles from LZMA (the BuildAssetBundles default, which has to be
        // decompressed whole at load time) to chunk-based LZ4 (loads fast, and straight from a file
        // path). Content is untouched: every file in lz4_in is converted as-is into lz4_out, no
        // re-import, no re-build. Used when a mod loads dozens of bundles at game startup.
        public static void RecompressBundlesToLZ4()
        {
            const string inDir = "D:/PvZ2RipTest/lz4_in";
            const string outDir = "D:/PvZ2RipTest/lz4_out";
            Directory.CreateDirectory(outDir);

            var files = Directory.GetFiles(inDir).Where(f => !f.EndsWith(".manifest")).OrderBy(f => f).ToList();
            var pending = new Queue<string>(files);
            AssetBundleRecompressOperation current = null;
            string currentName = null;
            int failed = 0;

            EditorApplication.update += () =>
            {
                if (current != null)
                {
                    if (!current.isDone) return;
                    if (!current.success)
                    {
                        failed++;
                        Debug.LogError($"[PvZBundleBuilder] LZ4 recompress failed for {currentName}: {current.humanReadableResult}");
                    }
                    else
                    {
                        Debug.Log($"[PvZBundleBuilder] LZ4: {currentName} done");
                    }
                    current = null;
                }

                if (pending.Count == 0)
                {
                    int written = Directory.GetFiles(outDir).Length;
                    if (written != files.Count) failed++;
                    Debug.Log($"[PvZBundleBuilder] Recompressed {files.Count - failed}/{files.Count} bundle(s), {written} file(s) in {outDir}");
                    EditorApplication.Exit(failed == 0 ? 0 : 1);
                    return;
                }

                var next = pending.Dequeue();
                currentName = Path.GetFileName(next);
                try
                {
                    // LZ4Runtime (not the editor-only BuildCompression.LZ4 preset) is what recompression accepts.
                    current = AssetBundle.RecompressAssetBundleAsync(next, Path.Combine(outDir, currentName), BuildCompression.LZ4Runtime, 0);
                }
                catch (Exception e)
                {
                    failed++;
                    current = null;
                    Debug.LogError($"[PvZBundleBuilder] LZ4 recompress could not start for {currentName}: {e.Message}");
                }
            };
        }

        // Batch entry point: imports every plant exported under D:/PvZ2RipTest/export_all
        // (one subfolder per plant, each with frames/ + sounds/), tags each resulting
        // prefab + its sounds with a per-plant AssetBundle name, then builds all of
        // them in a single BuildAssetBundles pass.
        // If D:/PvZ2RipTest/build_only.txt exists (one plant name per line,
        // case-insensitive), only those plants are imported/built - lets us
        // regenerate a handful of plants without touching the rest. Delete or
        // rename the file to go back to processing everything under exportRoot.
        public static void ImportAndBuildAllRipped()
        {
            const string exportRoot = "D:/PvZ2RipTest/export_all";
            string outputDir = "D:/PvZ2RipTest/bundles";
            const string filterFile = "D:/PvZ2RipTest/build_only.txt";
            const string outputDirFile = "D:/PvZ2RipTest/build_outdir.txt";
            const float sampleRate = DefaultSampleRate;

            // Optional: build somewhere else (first line of build_outdir.txt), so a trial build can never
            // touch the master bundles folder. Delete the file to go back to D:/PvZ2RipTest/bundles.
            if (File.Exists(outputDirFile))
            {
                var firstLine = File.ReadAllLines(outputDirFile).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                if (!string.IsNullOrEmpty(firstLine))
                {
                    outputDir = firstLine;
                    Debug.Log($"[PvZBundleBuilder] build_outdir.txt present - output goes to {outputDir}");
                }
            }

            var succeeded = new List<string>();
            var failed = new List<(string name, string error)>();

            if (!Directory.Exists(exportRoot))
            {
                Debug.LogError($"[PvZBundleBuilder] export root not found: {exportRoot}");
                EditorApplication.Exit(1);
                return;
            }

            HashSet<string> filter = null;
            if (File.Exists(filterFile))
            {
                filter = new HashSet<string>(
                    File.ReadAllLines(filterFile)
                        .Select(l => l.Trim().ToUpperInvariant())
                        .Where(l => l.Length > 0));
                Debug.Log($"[PvZBundleBuilder] build_only.txt present - restricting to: {string.Join(", ", filter)}");
            }

            foreach (var plantDir in Directory.GetDirectories(exportRoot).OrderBy(p => p))
            {
                string rawName = Path.GetFileName(plantDir);
                if (filter != null && !filter.Contains(rawName.ToUpperInvariant()))
                {
                    continue;
                }
                string plantName = rawName.ToLowerInvariant();
                string framesDir = $"{plantDir}/frames";
                string soundsDir = $"{plantDir}/sounds";
                bool skipProjectileArt = NoProjectileImport.Contains(plantName);
                string projectileFramesDir = skipProjectileArt ? null : $"{plantDir}/projectile/frames";
                string projectileHitFramesDir = skipProjectileArt ? null : $"{plantDir}/projectile_hit/frames";
                string seedPacketPng = $"{plantDir}/seedpacket/SPR_SeedPacket_{plantName}.png";
                if (!File.Exists(seedPacketPng))
                {
                    // rip_plant.py names the file with the resolved camel-case plant
                    // name, not the lowercase folder name - fall back to a glob.
                    var seedDir = $"{plantDir}/seedpacket";
                    seedPacketPng = Directory.Exists(seedDir)
                        ? Directory.GetFiles(seedDir, "*.png").FirstOrDefault()
                        : null;
                }

                try
                {
                    if (!Directory.Exists(framesDir))
                    {
                        throw new DirectoryNotFoundException(framesDir);
                    }
                    PvZRipImporter.ImportPlantFull(plantName, framesDir, soundsDir,
                        projectileFramesDir, projectileHitFramesDir, seedPacketPng,
                        SampleRateOverrides.TryGetValue(plantName, out var plantSampleRate) ? plantSampleRate : sampleRate,
                        ExcludedPlantLabels.TryGetValue(plantName, out var excluded) ? excluded : null);

                    // Per-plant Animator corrections (default state, loops, clip chains) - the
                    // bulk defaults are wrong for plants whose clips aren't literally named idle/attack.
                    ApplyPlantAnimatorFixes(plantName);

                    // Extra effects the plant spawns on its own (plants.json "effects"), each its own prefab.
                    var effectNames = PvZRipImporter.ImportPlantEffects(plantName, plantDir,
                        SampleRateOverrides.TryGetValue(plantName, out var effectSampleRate) ? effectSampleRate : sampleRate);
                    ApplyEffectAnimatorFixes(plantName);

                    string bundleName = $"pvz{plantName}bundle";
                    TagPlantBundle(bundleName, plantName,
                        hasProjectile: projectileFramesDir != null && Directory.Exists(projectileFramesDir),
                        hasImpact: projectileHitFramesDir != null && Directory.Exists(projectileHitFramesDir),
                        hasSeedPacket: !string.IsNullOrEmpty(seedPacketPng),
                        effectNames: effectNames);

                    // Frame-driven PlaySound Animation Events from the rip's sounds_manifest.json
                    // (no-op if the plant was ripped before plant_sounds.py existed).
                    BakeSoundEventsForPlant(plantName, rawName);

                    // Hand-placed sounds on clips the PAM does not describe (projectile loops).
                    ApplyHandBakedSounds(plantName);

                    succeeded.Add(plantName);
                }
                catch (Exception e)
                {
                    failed.Add((rawName, e.Message));
                    Debug.LogError($"[PvZBundleBuilder] Import failed for '{rawName}': {e}");
                }
            }

            Debug.Log($"[PvZBundleBuilder] Imported {succeeded.Count} plant(s), {failed.Count} failed: " +
                      string.Join(", ", failed.Select(f => f.name)));

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Directory.CreateDirectory(outputDir);

            AssetBundleManifest manifest;
            if (filter != null)
            {
                // build_only.txt present: build just the bundles of the plants imported in this run, so the
                // other tagged plants in the project are neither rebuilt nor rewritten (an unrestricted
                // BuildAssetBundles rewrites every tagged bundle, Dusk Lobber's included).
                var builds = succeeded.Select(p => $"pvz{p}bundle")
                    .Select(b => new AssetBundleBuild { assetBundleName = b, assetNames = AssetDatabase.GetAssetPathsFromAssetBundle(b) })
                    .ToArray();
                manifest = BuildPipeline.BuildAssetBundles(
                    outputDir, builds,
                    BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                    BuildTarget.StandaloneWindows64);
            }
            else
            {
                manifest = BuildPipeline.BuildAssetBundles(
                    outputDir,
                    BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                    BuildTarget.StandaloneWindows64);
            }

            if (manifest == null)
            {
                Debug.LogError("[PvZBundleBuilder] BuildAssetBundles failed - manifest is null.");
                EditorApplication.Exit(1);
                return;
            }

            Debug.Log($"[PvZBundleBuilder] Built {manifest.GetAllAssetBundles().Length} bundle(s) -> {outputDir}");
            EditorApplication.Exit(0);
        }

        // Batch entry point for rebuilding the bundles of the plants listed in build_only.txt from the project's
        // CURRENT state, without re-importing anything (no ImportPlantFull, so hand-tuned prefabs, controllers and
        // sounds are untouched) and without re-tagging - the bundle names already stored in the .meta files are used.
        // For swapping one asset (e.g. the seed packet PNG under Assets/plantrip/<plant>/) and rebuilding.
        // build_outdir.txt (optional) redirects the output; chunk-compressed (LZ4) like the other entry points.
        public static void RebuildTaggedBundlesOnly()
        {
            string outputDir = "D:/PvZ2RipTest/bundles";
            const string filterFile = "D:/PvZ2RipTest/build_only.txt";
            const string outputDirFile = "D:/PvZ2RipTest/build_outdir.txt";

            if (File.Exists(outputDirFile))
            {
                var firstLine = File.ReadAllLines(outputDirFile).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                if (!string.IsNullOrEmpty(firstLine)) outputDir = firstLine;
            }
            if (!File.Exists(filterFile))
            {
                Debug.LogError("[PvZBundleBuilder] RebuildTaggedBundlesOnly needs build_only.txt (the plants to rebuild).");
                EditorApplication.Exit(1);
                return;
            }

            AssetDatabase.Refresh();
            var builds = new List<AssetBundleBuild>();
            foreach (var raw in File.ReadAllLines(filterFile).Select(l => l.Trim().ToLowerInvariant()).Where(l => l.Length > 0))
            {
                string bundleName = $"pvz{raw}bundle";
                var members = AssetDatabase.GetAssetPathsFromAssetBundle(bundleName);
                if (members.Length == 0)
                {
                    Debug.LogError($"[PvZBundleBuilder] '{bundleName}' has no tagged assets - nothing to build.");
                    EditorApplication.Exit(1);
                    return;
                }
                Debug.Log($"[PvZBundleBuilder] '{bundleName}': {members.Length} members");
                builds.Add(new AssetBundleBuild { assetBundleName = bundleName, assetNames = members });
            }

            Directory.CreateDirectory(outputDir);
            var manifest = BuildPipeline.BuildAssetBundles(
                outputDir, builds.ToArray(),
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);
            if (manifest == null)
            {
                Debug.LogError("[PvZBundleBuilder] BuildAssetBundles failed - manifest is null.");
                EditorApplication.Exit(1);
                return;
            }
            Debug.Log($"[PvZBundleBuilder] Built {manifest.GetAllAssetBundles().Length} bundle(s) -> {outputDir}");
            EditorApplication.Exit(0);
        }

        // Batch entry point for ADDING a plant's extra effects (plants.json "effects", exported by
        // `rip_plant.py --effects-only`) to its bundle WITHOUT re-importing the plant: unlike
        // ImportAndBuildAllRipped it never calls ImportPlantFull, so the plant prefab, clips, controller, sounds
        // and seed packet stay exactly as they are in the project. build_only.txt (required, one plant per
        // line) picks the plants; build_outdir.txt (optional) redirects the output, as in ImportAndBuildAllRipped.
        // Each plant's bundle is re-tagged (plant prefab + sounds + seed packet + effect prefabs) and only those
        // bundles are built, chunk-compressed (LZ4).
        public static void ImportEffectsAndBuildOnly()
        {
            const string exportRoot = "D:/PvZ2RipTest/export_all";
            string outputDir = "D:/PvZ2RipTest/bundles";
            const string filterFile = "D:/PvZ2RipTest/build_only.txt";
            const string outputDirFile = "D:/PvZ2RipTest/build_outdir.txt";
            const float sampleRate = DefaultSampleRate;

            if (File.Exists(outputDirFile))
            {
                var firstLine = File.ReadAllLines(outputDirFile).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                if (!string.IsNullOrEmpty(firstLine)) outputDir = firstLine;
            }
            if (!File.Exists(filterFile))
            {
                Debug.LogError("[PvZBundleBuilder] ImportEffectsAndBuildOnly needs build_only.txt (the plants to rebuild).");
                EditorApplication.Exit(1);
                return;
            }

            var plants = File.ReadAllLines(filterFile).Select(l => l.Trim().ToUpperInvariant()).Where(l => l.Length > 0).ToList();
            var builds = new List<AssetBundleBuild>();
            foreach (var raw in plants)
            {
                string plantName = raw.ToLowerInvariant();
                string plantDir = $"{exportRoot}/{raw}";
                var effectNames = PvZRipImporter.ImportPlantEffects(plantName, plantDir,
                    SampleRateOverrides.TryGetValue(plantName, out var rate) ? rate : sampleRate);
                if (effectNames.Count == 0)
                {
                    Debug.LogError($"[PvZBundleBuilder] '{plantName}': no effects under {plantDir}/effects - nothing to build.");
                    EditorApplication.Exit(1);
                    return;
                }

                string seedDir = $"Assets/plantrip/{plantName}";
                bool hasSeedPacket = File.Exists($"{seedDir}/SPR_SeedPacket_{plantName}.png");
                string bundleName = $"pvz{plantName}bundle";
                TagPlantBundle(bundleName, plantName, hasProjectile: false, hasImpact: false,
                    hasSeedPacket: hasSeedPacket, effectNames: effectNames);
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
                var members = AssetDatabase.GetAssetPathsFromAssetBundle(bundleName);
                Debug.Log($"[PvZBundleBuilder] '{bundleName}' members: {string.Join(", ", members)}");
                builds.Add(new AssetBundleBuild { assetBundleName = bundleName, assetNames = members });
            }

            Directory.CreateDirectory(outputDir);
            var manifest = BuildPipeline.BuildAssetBundles(
                outputDir, builds.ToArray(),
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);
            if (manifest == null)
            {
                Debug.LogError("[PvZBundleBuilder] BuildAssetBundles failed - manifest is null.");
                EditorApplication.Exit(1);
                return;
            }
            Debug.Log($"[PvZBundleBuilder] Built {manifest.GetAllAssetBundles().Length} bundle(s) -> {outputDir}");
            EditorApplication.Exit(0);
        }

        // Batch entry point for rebuilding a single already-imported plant's
        // bundle from the project's CURRENT state (hand-tuned Animator
        // transitions, etc.) - deliberately does NOT call
        // PvZRipImporter.ImportPlantFull, which would regenerate the prefab
        // and ac.controller from scratch off the bulk-export defaults and
        // wipe out any per-plant fixes made in the Editor since import.
        public static void BuildBambooSpartanBundle()
        {
            const string outputDir = "D:/PvZ2RipTest/bundles";
            TagPlantBundle("pvzbamboospartanbundle", "bamboospartan",
                hasProjectile: false, hasImpact: false, hasSeedPacket: true);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Directory.CreateDirectory(outputDir);

            var manifest = BuildPipeline.BuildAssetBundles(
                outputDir,
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);

            if (manifest == null)
            {
                Debug.LogError("[PvZBundleBuilder] BuildAssetBundles failed - manifest is null.");
                EditorApplication.Exit(1);
                return;
            }

            Debug.Log($"[PvZBundleBuilder] Built bamboospartan bundle -> {outputDir}/pvzbamboospartanbundle");
            EditorApplication.Exit(0);
        }

        // First-time import + build for Endurian: unlike BambooSpartan this
        // plant has never been imported into the Unity project before, so
        // this does the full fresh ImportPlantFull (not just a rebuild of an
        // already-hand-tuned prefab) and then fixes up the resulting
        // AnimatorController in code, since there's nothing to hand-edit in
        // the Editor yet.
        public static void BuildEndurianBundle()
        {
            const float sampleRate = DefaultSampleRate;
            const string plantName = "endurian";
            const string framesDir = "D:/PvZ2RipTest/export_all/ENDURIAN/frames";
            const string soundsDir = "D:/PvZ2RipTest/export_all/ENDURIAN/sounds";
            const string seedPacketPng = "D:/PvZ2RipTest/export_all/ENDURIAN/seedpacket/SPR_SeedPacket_Endurian.png";
            const string outputDir = "D:/PvZ2RipTest/bundles";

            PvZRipImporter.ImportPlantFull(plantName, framesDir, soundsDir, null, null, seedPacketPng, sampleRate);

            string modelsRoot = $"Assets/plantrip/{plantName}/models/default";
            FixEndurianAnimatorController($"{modelsRoot}/plant/ac.controller", $"{modelsRoot}/plant");

            TagPlantBundle("pvzendurianbundle", plantName, hasProjectile: false, hasImpact: false, hasSeedPacket: true);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Directory.CreateDirectory(outputDir);

            var manifest = BuildPipeline.BuildAssetBundles(
                outputDir,
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);

            if (manifest == null)
            {
                Debug.LogError("[PvZBundleBuilder] BuildAssetBundles failed - manifest is null.");
                EditorApplication.Exit(1);
                return;
            }

            Debug.Log($"[PvZBundleBuilder] Built endurian bundle -> {outputDir}/pvzendurianbundle");
            EditorApplication.Exit(0);
        }

        // Endurian has 3 health-tier idle poses and 3 matching intro/loop/outro
        // attack sequences (attack_start/loop/end_damage[N]) - the bulk
        // importer's generic heuristics get this wrong in three ways: (1) the
        // idle-pose clips don't contain "idle"/"water"/"loop" so they're
        // wrongly built as one-shot instead of looping, (2) every one-shot
        // state's auto-generated exit-time transition points at the
        // bulk-picked default state instead of each attack's own matching
        // loop/idle-tier target, and (3) the default state itself needs to be
        // his real resting pose.
        //
        // The frame-rip folders (and therefore the imported clip/state names)
        // were renamed before import: the game's own periodic idle-refresh
        // call expects literal state names "idle"/"idle2"/"idle3" for the
        // three health-tier poses (previously misnamed "damage/damage2/
        // damage3" here, which caused that native call to instead snap him to
        // whatever WAS named "idle" - whichever we'd repurposed as a
        // stand-in). The genuine plant-food-upgraded look formerly at
        // "idle"/"idle2" was renamed to "armor"/"armor2" to free up the name.
        // attack_start/loop/end_damage[N] keep their original names - only
        // the idle poses moved.
        static void FixEndurianAnimatorController(string controllerPath, string clipRoot)
        {
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
            if (controller == null)
            {
                Debug.LogError($"[PvZBundleBuilder] Could not load Endurian's AnimatorController at {controllerPath}");
                return;
            }

            var stateMachine = controller.layers[0].stateMachine;
            var statesByName = new Dictionary<string, AnimatorState>();
            foreach (var childState in stateMachine.states)
            {
                statesByName[childState.state.name] = childState.state;
            }

            AnimatorState Get(string name)
            {
                if (!statesByName.TryGetValue(name, out var s))
                {
                    Debug.LogError($"[PvZBundleBuilder] Endurian AnimatorController is missing expected state '{name}'.");
                }
                return s;
            }

            foreach (var loopingLabel in new[]
                     {
                         "idle", "idle2", "idle3",
                         "attack_loop_damage", "attack_loop_damage2", "attack_loop_damage3"
                     })
            {
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{clipRoot}/{loopingLabel}/{loopingLabel}.anim");
                if (clip == null)
                {
                    Debug.LogError($"[PvZBundleBuilder] Could not find Endurian clip '{loopingLabel}' to force looping.");
                    continue;
                }
                var settings = AnimationUtility.GetAnimationClipSettings(clip);
                settings.loopTime = true;
                AnimationUtility.SetAnimationClipSettings(clip, settings);
            }

            void Rewire(string fromName, string toName)
            {
                var from = Get(fromName);
                var to = Get(toName);
                if (from == null || to == null) return;

                foreach (var t in from.transitions)
                {
                    from.RemoveTransition(t);
                }

                var transition = from.AddTransition(to);
                transition.hasExitTime = true;
                transition.exitTime = 1f;
                transition.duration = 0f;
                transition.hasFixedDuration = true;
            }

            for (int tier = 1; tier <= 3; tier++)
            {
                string suffix = tier == 1 ? "" : tier.ToString();
                string idleName = tier == 1 ? "idle" : $"idle{tier}";
                Rewire($"attack_start_damage{suffix}", $"attack_loop_damage{suffix}");
                Rewire($"attack_end_damage{suffix}", idleName);
            }

            var idleState = Get("idle");
            if (idleState != null)
            {
                stateMachine.defaultState = idleState;
            }

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
        }

        // First-time import + build for Celery Stalker - real PvZ2 rip, never
        // imported before, same fresh-import-then-fix-in-code approach as
        // Endurian.
        public static void BuildCelerystalkerBundle()
        {
            const float sampleRate = DefaultSampleRate;
            const string plantName = "celerystalker";
            const string framesDir = "D:/PvZ2RipTest/export_all/CELERYSTALKER/frames";
            const string soundsDir = "D:/PvZ2RipTest/export_all/CELERYSTALKER/sounds";
            const string seedPacketPng = "D:/PvZ2RipTest/export_all/CELERYSTALKER/seedpacket/SPR_SeedPacket_CeleryStalker.png";
            const string outputDir = "D:/PvZ2RipTest/bundles";

            PvZRipImporter.ImportPlantFull(plantName, framesDir, soundsDir, null, null, seedPacketPng, sampleRate);

            string modelsRoot = $"Assets/plantrip/{plantName}/models/default";
            FixCelerystalkerAnimatorController($"{modelsRoot}/plant/ac.controller");

            TagPlantBundle("pvzcelerystalkerbundle", plantName, hasProjectile: false, hasImpact: false, hasSeedPacket: true);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Directory.CreateDirectory(outputDir);

            var manifest = BuildPipeline.BuildAssetBundles(
                outputDir,
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);

            if (manifest == null)
            {
                Debug.LogError("[PvZBundleBuilder] BuildAssetBundles failed - manifest is null.");
                EditorApplication.Exit(1);
                return;
            }

            Debug.Log($"[PvZBundleBuilder] Built celerystalker bundle -> {outputDir}/pvzcelerystalkerbundle");
            EditorApplication.Exit(0);
        }

        // Safe, rebuild-only re-application of FixCelerystalkerAnimatorController
        // (e.g. after tweaking which state is the Animator's default) onto the
        // ALREADY-imported prefab - deliberately does NOT call
        // BuildCelerystalkerBundle above, which reimports from scratch and
        // would wipe out hand-baked Animation Events added in the Editor
        // since import. FixCelerystalkerAnimatorController itself is
        // idempotent (just adjusts the existing controller asset in place),
        // safe to call standalone like this.
        public static void FixCelerystalkerDefaultsAndBuild()
        {
            const string outputDir = "D:/PvZ2RipTest/bundles";
            const string plantName = "celerystalker";

            FixCelerystalkerAnimatorController($"Assets/plantrip/{plantName}/models/default/plant/ac.controller");

            TagPlantBundle("pvzcelerystalkerbundle", plantName, hasProjectile: false, hasImpact: false, hasSeedPacket: true);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Directory.CreateDirectory(outputDir);

            var manifest = BuildPipeline.BuildAssetBundles(
                outputDir,
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);

            if (manifest == null)
            {
                Debug.LogError("[PvZBundleBuilder] BuildAssetBundles failed - manifest is null.");
                EditorApplication.Exit(1);
                return;
            }

            Debug.Log($"[PvZBundleBuilder] Built celerystalker bundle (defaults fix only, no reimport) -> {outputDir}/pvzcelerystalkerbundle");
            EditorApplication.Exit(0);
        }

        // Celery Stalker's clip names (idle/idle2/idle3/idle4/idle_down/
        // idle_down2/idle_down3/attack_loop/water) all contain "idle"/"loop"/
        // "water", so the bulk importer's IsLoopingLabel heuristic already
        // gets looping right with no fixing needed here - unlike Endurian.
        // What it gets wrong is the one-shot exit-time transitions: every
        // one-shot clip (down/up/attack/attack_end/plantfood*) gets
        // auto-wired to the single bulk-picked default state, when each
        // actually needs its own specific target:
        //   down -> idle_down (hidden, tier-1 default)
        //   up -> idle (revealed, tier-1 default)
        //   attack -> attack_loop
        //   attack_end -> idle
        // (plantfood* are left alone - not used, since this mod doesn't
        // implement plant food effects.) down/up/attack_end only ever land
        // on the tier-1 look regardless of current health tier since there's
        // just one shared clip for each, not per-tier variants like
        // Endurian's attack states - CelerystalkerBehaviorController
        // re-asserts the correct tier shortly after, once it's sure the
        // transition clip itself has finished playing.
        static void FixCelerystalkerAnimatorController(string controllerPath)
        {
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
            if (controller == null)
            {
                Debug.LogError($"[PvZBundleBuilder] Could not load Celery Stalker's AnimatorController at {controllerPath}");
                return;
            }

            var stateMachine = controller.layers[0].stateMachine;
            var statesByName = new Dictionary<string, AnimatorState>();
            foreach (var childState in stateMachine.states)
            {
                statesByName[childState.state.name] = childState.state;
            }

            AnimatorState Get(string name)
            {
                if (!statesByName.TryGetValue(name, out var s))
                {
                    Debug.LogError($"[PvZBundleBuilder] Celery Stalker AnimatorController is missing expected state '{name}'.");
                }
                return s;
            }

            void Rewire(string fromName, string toName)
            {
                var from = Get(fromName);
                var to = Get(toName);
                if (from == null || to == null) return;

                foreach (var t in from.transitions)
                {
                    from.RemoveTransition(t);
                }

                var transition = from.AddTransition(to);
                transition.hasExitTime = true;
                transition.exitTime = 1f;
                transition.duration = 0f;
                transition.hasFixedDuration = true;
            }

            Rewire("down", "idle_down");
            Rewire("up", "idle");
            Rewire("attack", "attack_loop");
            Rewire("attack_end", "idle");

            // Real PvZ2 Celery Stalker starts standing up the instant he's
            // planted, not hidden - "idle" (not "idle_down") is the correct
            // default so no PlayAnimation call is needed for the starting
            // pose at all (calling PlayAnimation this early in a plant's
            // life doesn't reliably take effect - confirmed as a real bug).
            var idleState = Get("idle");
            if (idleState != null)
            {
                stateMachine.defaultState = idleState;
            }

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
        }

        // Tumbleweed was imported via ImportAndBuildAllRipped (build_only.txt
        // restricted to just TUMBLEWEED so the other already-hand-tuned plants
        // weren't touched). Its bulk-picked defaults are wrong for what the
        // gameplay code needs.
        //
        // Plant default is "attack2" (was "idle2_1") - same fix as Celery
        // Stalker's idle_down->idle: calling PlayAnimation this early in a
        // plant's life doesn't reliably take effect (confirmed repeatedly),
        // so instead of trying to trigger the vanish-into-light transition at
        // spawn, the Animator just starts on it directly. No literal "idle"
        // label exists among idle1_1/idle1_2/attack/idle2_1/idle2_2/attack2/
        // idle3_1/idle3_2/attack3, so the bulk importer's "idle" fallback
        // picked whatever came first instead, hence needing this fix at all.
        // The launch sound is now baked directly onto attack2 in the Editor
        // (by hand, alongside the projectile's whoosh sounds) rather than
        // injected here - no PlaySound baking needed in this method anymore.
        //
        // projectile/projectile_hit still default to animation3 specifically
        // - the rolling and impact poses TumbleweedProjectileBehaviorController
        // expects to already be showing without having to explicitly switch
        // state at runtime. animation3 also isn't "idle"/"water"/"loop"-named
        // so the bulk importer's IsLoopingLabel heuristic built it as
        // one-shot - forced to loop here since the projectile needs to keep
        // rolling continuously, not freeze after one cycle.
        static void FixTumbleweedAnimatorControllers()
        {
            const string root = "Assets/plantrip/tumbleweed/models/default";

            SetDefaultState($"{root}/plant/ac.controller", "attack2");
            SetDefaultState($"{root}/projectile/ac.controller", "animation3");
            SetDefaultState($"{root}/projectile_hit/ac.controller", "animation3");

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{root}/projectile/animation3/animation3.anim");
            if (clip == null)
            {
                Debug.LogError("[PvZBundleBuilder] Could not find Tumbleweed projectile's animation3 clip to force looping.");
            }
            else
            {
                var settings = AnimationUtility.GetAnimationClipSettings(clip);
                settings.loopTime = true;
                AnimationUtility.SetAnimationClipSettings(clip, settings);
            }

            // The lit ball's rolling loop (TumbleweedOnFire's animation4, the fire twin of animation3): the code switches the
            // Animator to it when the ball passes a Torchwood, so it loops like animation3 and has no exit transition either.
            ForceLoop($"{root}/projectile", "animation4");
        }

        // Animator corrections for a plant's effect prefabs (effects/<name>/ac.controller). They have to run after
        // PvZRipImporter.ImportPlantEffects, which is what generates those controllers and clips.
        static void ApplyEffectAnimatorFixes(string plantName)
        {
            string effects = $"Assets/plantrip/{plantName}/models/default/effects";
            string shot = $"Assets/plantrip/{plantName}/models/default/projectile";
            switch (plantName)
            {
                case "dartichoke":
                    // The critical leaf's flight clip loops.
                    ForceLoop($"{effects}/crit", "animation");
                    break;

                case "grapeshot":
                    // The grape in flight keeps spinning, on its forward clip (the code turns it to its heading).
                    SetDefaultState($"{effects}/grape/ac.controller", "animation_forward");
                    ForceLoop($"{effects}/grape", "animation_forward");
                    break;

                // ---- batch 11 (2027-01-01): shots that loop, and the clips that are not first in their PAM ----
                case "caulipower":
                    ForceLoop($"{shot}", "animation");
                    break;

                case "rotorutabaga":
                    ForceLoop($"{shot}", "animation");
                    break;

                case "redstinger":
                    ForceLoop($"{shot}", "animation");
                    break;

                case "goopeashooter":
                    SetDefaultState($"{shot}/ac.controller", "projectile_t1");
                    ForceLoop($"{shot}", "projectile_t1");
                    break;

                case "strawburst":
                    SetDefaultState($"{shot}/ac.controller", "projectile1");
                    ForceLoop($"{shot}", "projectile1", "projectile2", "projectile3");
                    break;

                case "turkeypult":
                    ForceLoop($"{shot}", "animation");
                    ForceLoop($"{effects}/turkey", "walk", "eat");
                    SetDefaultState($"{effects}/turkey/ac.controller", "born");
                    RewireExit($"{effects}/turkey/ac.controller", "born", "walk");
                    ClearTransitions($"{effects}/turkey/ac.controller", "walk", "eat");
                    break;

                case "heathseeker":
                    ForceLoop($"{shot}", "projectile_t1");
                    SetDefaultState($"{shot}/ac.controller", "projectile_t1");
                    break;

                case "meteorflower":
                    ForceLoop($"{shot}", "animation");
                    SetDefaultState($"{effects}/molten/ac.controller", "spawn");
                    RewireExit($"{effects}/molten/ac.controller", "spawn", "loop");
                    ForceLoop($"{effects}/molten", "loop");
                    ClearTransitions($"{effects}/molten/ac.controller", "loop");
                    break;

                case "electricpeel":
                    ForceLoop($"{shot}", "electricpeel_projectile");
                    break;

                case "electriccurrant":
                    ForceLoop($"{effects}/fence_h", "animation");
                    break;

            }
        }

        // Animator corrections for the PvZ2 ports that go through ImportAndBuildAllRipped (see
        // ApplyPlantAnimatorFixes callers). Runs right after ImportPlantFull, which regenerates the
        // controller from the bulk defaults every time, so it is safe to re-run.
        static void ApplyPlantAnimatorFixes(string plantName)
        {
            string root = $"Assets/plantrip/{plantName}/models/default/plant";
            string controllerPath = $"{root}/ac.controller";

            switch (plantName)
            {
                // ---- batch 11 (2027-01-01) ----
                case "toadstool":
                    // The gulp leads into the chewing hold; the controller leaves it for idle.
                    RewireExit(controllerPath, "attack_swallow", "attack_loop chew");
                    ForceLoop(root, "attack_open_loop", "attack_loop chew");
                    ClearTransitions(controllerPath, "attack_open_loop", "attack_loop chew");
                    break;

                case "caulipower":
                    SetDefaultState(controllerPath, "idle1_1");
                    RewireExit(controllerPath, "attack", "idle1_1");
                    break;

                case "redstinger":
                    // One idle per column form: the back one is the default, the other two are held by the controller.
                    SetDefaultState(controllerPath, "idle1_1");
                    RewireExit(controllerPath, "attack1", "idle1_1");
                    RewireExit(controllerPath, "attack2", "idle2_1");
                    SetStateSpeed(controllerPath, "attack1", 1.3f);
                    break;

                case "goopeashooter":
                    // The clip (1.6 s) is longer than the firing interval: played a little faster so no shot is lost.
                    SetStateSpeed(controllerPath, "attack", 1.3f);
                    break;

                case "shrinking_violet":
                    // 6.4 s as drawn; she goes off on contact.
                    SetStateSpeed(controllerPath, "attack", 2.5f);
                    break;

                case "electricpeel":
                    // Throws, stands bare while the peel is out, then the controller plays the catch.
                    RewireExit(controllerPath, "attack", "attack2");
                    ForceLoop(root, "attack2");
                    ClearTransitions(controllerPath, "attack2");
                    break;

                case "parsnip":
                    ForceLoop(root, "attack_run");
                    ClearTransitions(controllerPath, "attack_run");
                    break;

                case "strawburst":
                    SetDefaultState(controllerPath, "stage1_idle");
                    RewireExit(controllerPath, "stage1_transform", "stage2_idle");
                    RewireExit(controllerPath, "stage2_transform", "stage3_idle");
                    RewireExit(controllerPath, "stage1_attack", "stage1_cooldown");
                    RewireExit(controllerPath, "stage2_attack", "stage1_cooldown");
                    RewireExit(controllerPath, "stage3_attack", "stage1_cooldown");
                    RewireExit(controllerPath, "stage1_spawn", "stage1_idle");
                    ForceLoop(root, "stage1_cooldown");
                    ClearTransitions(controllerPath, "stage1_cooldown");
                    break;

                case "electriccurrant":
                case "heathseeker":
                    RewireExit(controllerPath, "attack_start", "attack_loop");
                    ForceLoop(root, "attack_loop");
                    ClearTransitions(controllerPath, "attack_loop");
                    break;

                // ---- The six original CC2 plants (re-imported at 30 fps 2026-11-22). Their hand fixes used to
                // live in per-plant Build<Plant>Bundle/Fix* methods run once in the Editor; the same fixes are
                // applied here so a fresh ImportPlantFull reproduces them. ----
                case "firepeashooter":
                    // Nothing: bulk defaults (idle default, attack -> idle) are what the shipped controller had.
                    break;

                case "bamboospartan":
                    // The Battle Trance attack and the shield-break land in the Battle Trance idle, not in the
                    // bulk-default "idle" (shipped controller, hand-fixed in the Editor in 2026-09).
                    RewireExit(controllerPath, "battle_trance_attack", "battle_trance_idle1");
                    RewireExit(controllerPath, "battle_trance_shield_break", "battle_trance_idle1");
                    break;

                case "endurian":
                    FixEndurianAnimatorController(controllerPath, root);
                    break;

                case "celerystalker":
                    FixCelerystalkerAnimatorController(controllerPath);
                    break;

                case "iceweed":
                    FixIceweedAnimatorController(controllerPath);
                    break;

                case "tumbleweed":
                {
                    FixTumbleweedAnimatorControllers();
                    // attack2 is the Animator's default state and never returns anywhere (the shipped controller
                    // had no transition on it); the bulk import gave it an exit back to idle1_1.
                    ClearTransitions(controllerPath, "attack2");
                    // The projectile's rolling loop (animation3) and the hit effect's default clip (animation3)
                    // kept the bulk-default exit transition to "animation". At 12 fps that was never reached
                    // (the loop is 2.4 s, the hit effect is destroyed after 1 s), at 30 fps it is: the ball would
                    // switch to the one-shot "animation" clip after 1 s and freeze on its last frame, and the
                    // splat would play a second, different splat. Dropping them keeps the intended behaviour
                    // (roll continuously / play the splat once).
                    string modelsRoot = "Assets/plantrip/tumbleweed/models/default";
                    ClearTransitions($"{modelsRoot}/projectile/ac.controller", "animation3", "animation4");
                    ClearTransitions($"{modelsRoot}/projectile_hit/ac.controller", "animation3");
                    break;
                }

                case "dusklobber":
                    // The thorn bulb's flight clip ("animation", 10 frames) is a spinning loop whose last frame
                    // joins its first. The bulk default plays it once: 0.83 s at 12 fps (the lob flies longer, so
                    // it froze for its last stretch), 0.33 s at 30 fps - loop it for the whole flight.
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "animation");
                    break;

                case "explodeonut":
                    // Same layout as Primal Wall-nut: idle/idle2/idle3 are the metal-armoured Plant Food look,
                    // the normal nut is damage (fresh) -> damage2 -> damage3 (cracked), switched by health.
                    ForceLoop(root, "damage", "damage2", "damage3");
                    ClearTransitions(controllerPath, "damage", "damage2", "damage3");
                    SetDefaultState(controllerPath, "damage");
                    break;

                case "megagatling":
                    // The giant pea's flight clip ("animation") is a looping ball; the bulk default would
                    // play it once. (attack returns to idle through the bulk default transition.)
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "animation");
                    break;

                case "primal_wallnut":
                    // "idle"/"idle2" in the PAM are the stone-armoured Plant Food look; the normal
                    // nut is "damage" (fresh) -> "damage2" -> "damage3" (cracked). Make "damage"
                    // the default and loop all three; the behaviour controller switches between
                    // them as health drops, so none may fall back to a default on its own.
                    ForceLoop(root, "damage", "damage2", "damage3");
                    ClearTransitions(controllerPath, "damage", "damage2", "damage3");
                    SetDefaultState(controllerPath, "damage");
                    break;

                case "peapod":
                    // Stackable (1-5 heads): idle/idle2..idle5 and attack/"attack 2".."attack 5" (the state
                    // names contain a space). Each attack returns to the idle of its own head count
                    // instead of the bulk default (1-head idle); "attack" -> "idle" already is the default.
                    for (int heads = 2; heads <= 5; heads++)
                    {
                        RewireExit(controllerPath, $"attack {heads}", $"idle{heads}");
                    }
                    break;

                case "primal_peashooter":
                    // The rock pea's flight clip ("animation", 2 frames) is a looping ball.
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "animation");
                    break;

                case "snapdragon":
                    // Nothing: idle default, attack -> idle.
                    break;

                case "aloe":
                    // Charged (idle) -> attack (heal) -> idle_nocharge (loops while the heal recharges) ->
                    // charged (the "ready again" flourish) -> idle. The behaviour controller plays
                    // idle_nocharge/charged itself; the exits only have to land in the right place.
                    RewireExit(controllerPath, "attack", "idle_nocharge");
                    ClearTransitions(controllerPath, "idle_nocharge");
                    ForceLoop(root, "idle_nocharge");
                    RewireExit(controllerPath, "charged", "idle");
                    break;

                case "primal_potatomine":
                    // Buried from the moment it is planted: plant (digging in) -> plant_idle (loops, only the
                    // spike shows) -> [controller, after PvZ2's TimeUntilArmed] recover (emerges) -> idle (armed).
                    SetDefaultState(controllerPath, "plant");
                    RewireExit(controllerPath, "plant", "plant_idle");
                    ClearTransitions(controllerPath, "plant_idle");
                    ForceLoop(root, "plant_idle");
                    RewireExit(controllerPath, "recover", "idle");
                    break;

                case "springbean":
                    // idle -> [zombie close] attack (squashes flat, arms) -> idle3 (flat, loops, armed) ->
                    // [zombie touches] attack2 (springs up) -> recover (asleep, loops) -> [10 s] recover2 -> idle.
                    RewireExit(controllerPath, "attack", "idle3");
                    ClearTransitions(controllerPath, "idle3", "recover");
                    ForceLoop(root, "idle3", "recover");
                    RewireExit(controllerPath, "attack2", "recover");
                    RewireExit(controllerPath, "recover2", "idle");
                    break;

                // ---- 2026-11-25 round ----
                case "chardguard":
                    // Leaves 3 -> 2 -> 1 -> 0, like Spring Bean's charge / wait / spring, per leaf level N:
                    //   idle_leavesN (stands, loops) -> [controller, a zombie close] attack_leavesN (lies down) ->
                    //   attack_idle_leavesN (lying, loops: armed) -> [controller, a zombie in reach] attack_flip_leavesN
                    //   (springs up, the use_action marker is the shove, one leaf is flung off) -> idle_leaves(N-1).
                    // idle_leaves0 is the plain wall he stays as. The bulk default would send every one-shot back to the
                    // default state (idle_leaves3).
                    for (int n = 3; n >= 1; n--)
                    {
                        RewireExit(controllerPath, $"attack_leaves{n}", $"attack_idle_leaves{n}");
                        RewireExit(controllerPath, $"attack_flip_leaves{n}", $"idle_leaves{n - 1}");
                    }
                    break;

                case "nightshade":
                    // Nothing: idle default, attack -> idle.
                    break;

                case "sweetpotato":
                    // idle / idle_damage / idle_damage2 / idle_damage3 are PvZ2's own wear looks and all loop (bulk default); the controller switches by health.
                    break;

                case "cold_snapdragon":
                case "stunion":
                    // Nothing: idle default, attack -> idle (Stunion's OwnerDie removes it a moment before).
                    break;

                // ---- 2026-11-26 round ----
                case "sourshot":
                    // attack_start (wind-up) -> attack_loop (two shots) -> attack_end -> idle (the bulk default exit).
                    // The bulk default would send every one-shot straight back to idle.
                    RewireExit(controllerPath, "attack_start", "attack_loop");
                    RewireExit(controllerPath, "attack_loop", "attack_end");
                    // The lemon's flight clip is a looping spin.
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "animation");
                    break;

                case "pepperpult":
                    // idle default, attack -> idle (bulk default). The pepper's flight clip is a looping tumble.
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "animation");
                    break;

                case "pvine":
                case "electric_peashooter":
                    // idle default, attack -> idle (bulk default). The pea / electro ball flight clip is a looping spin.
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "animation");
                    break;

                case "snappea":
                    // idle -> burrow_start -> burrow_loop (holds while the plant "travels"; code ends it) ->
                    // burrow_attack01/03 -> burrow_return_chewing -> chewing_loop (holds for the chew; code ends it) ->
                    // head_fire -> idle (bulk default). burrow_return_idle is the swallow-less way home.
                    RewireExit(controllerPath, "burrow_start", "burrow_loop");
                    RewireExit(controllerPath, "burrow_attack01", "burrow_return_chewing");
                    RewireExit(controllerPath, "burrow_attack03", "burrow_return_chewing");
                    RewireExit(controllerPath, "burrow_return_chewing", "chewing_loop");
                    ClearTransitions(controllerPath, "burrow_loop", "chewing_loop");
                    ForceLoop(root, "burrow_loop", "chewing_loop");
                    // burrow_return_idle (the swallow-less way home, e.g. when the peas already killed the zombie) was
                    // imported as a loop with no exit, so the plant climbed out over and over: play it once into idle.
                    RewireExit(controllerPath, "burrow_return_idle", "idle");
                    ForceNoLoop(root, "burrow_return_idle");
                    // The head's flight clip is a looping pea.
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "animation");
                    break;

                case "infinut":
                    // plant (the projector lands, 30 frames) -> idle (healthy, loops) / damage / damage2 (loop; the
                    // behaviour controller switches by health). When the hologram is spent: die -> projector_idle
                    // (loops: only the projector is left) -> [controller, after PvZ2's 15 s] recover -> idle. The bulk
                    // default would start in idle and send every one-shot back to it.
                    SetDefaultState(controllerPath, "plant");
                    ForceLoop(root, "damage", "damage2");
                    ClearTransitions(controllerPath, "damage", "damage2", "projector_idle");
                    RewireExit(controllerPath, "plant", "idle");
                    RewireExit(controllerPath, "die", "projector_idle");
                    RewireExit(controllerPath, "recover", "idle");
                    break;

                // ---- 2026-12-06 round (the next 15 plants) ----
                case "citron":
                    // charge (loops into idle when it has played out) -> idle; attack -> recovery -> idle. The bulk default sends every
                    // one-shot back to idle; only attack's exit is rewired.
                    RewireExit(controllerPath, "attack", "recovery");
                    // The default "idle" is the glowing fully-lit orb (the 27 frames after the charge in the PAM); idle2 is his normal face.
                    // He must not rest in the lit state: recovery -> charge -> idle2, and idle2 holds (loops) until the next attack.
                    RewireExit(controllerPath, "recovery", "charge");
                    RewireExit(controllerPath, "charge", "idle2");
                    ForceLoop(root, "idle2");
                    ClearTransitions(controllerPath, "idle2");
                    // The plasma ball's flight is a looping orb.
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "Citron_Citrus_Orb");
                    break;

                case "coconutcannon":
                    // attack -> recover -> recover2 -> idle (the reload animation, the bulk default closes the chain).
                    RewireExit(controllerPath, "attack", "recover");
                    RewireExit(controllerPath, "recover", "recover2");
                    // The coconut's flight is a looping spin.
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "coconut_projectile");
                    break;

                case "dandelion":
                    // attack -> idle (bulk default); the seed's flight is a looping float.
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "animation");
                    break;

                case "bowlingbulb":
                    // The three bulbs (effects bulb1..3, used as projectile skins) are short spin loops.
                    for (int bulb = 1; bulb <= 3; bulb++)
                        ForceLoop($"Assets/plantrip/{plantName}/models/default/effects/bulb{bulb}", "animation");
                    break;

                case "sweetheartsnare":
                    // The back layer (the vines behind her): idle and idle2 loop; the controller plays idle / attack on it.
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/effects/back", "idle", "idle2");
                    break;

                // ---- 2026-12-08 round (night 2) ----
                case "pyroak":
                    // heal_start -> heal_loop -> loop_end (-> idle, bulk default): the self-heal plays through once.
                    RewireExit(controllerPath, "heal_start", "heal_loop");
                    RewireExit(controllerPath, "heal_loop", "loop_end");
                    break;

                case "banana":
                    // special (the launch) -> reload -> reload_idle (holds while he reloads; the controller ends it with reload_end -> idle).
                    RewireExit(controllerPath, "special", "reload");
                    RewireExit(controllerPath, "reload", "reload_idle");
                    ForceLoop(root, "reload_idle");
                    ClearTransitions(controllerPath, "reload_idle");
                    break;

                case "jackolantern":
                    // attack_start -> attack_loop (holds while he burns; the controller ends it with attack_end -> idle), and the
                    // same shape for the out-of-fuel pose.
                    RewireExit(controllerPath, "attack_start", "attack_loop");
                    ForceLoop(root, "attack_loop");
                    ClearTransitions(controllerPath, "attack_loop");
                    RewireExit(controllerPath, "empty_state_start", "empty_state_loop");
                    ForceLoop(root, "empty_state_loop");
                    ClearTransitions(controllerPath, "empty_state_loop");
                    break;

                case "voltsnapdragon":
                    // attack_start -> attack_loop (holds while the beam is on; the controller ends it with attack_end -> idle).
                    RewireExit(controllerPath, "attack_start", "attack_loop");
                    ForceLoop(root, "attack_loop");
                    ClearTransitions(controllerPath, "attack_loop");
                    // The bolt's four strengths: each keeps its own clip for as long as the effect lives (the bulk default would send
                    // every one of them back to the first).
                    {
                        string bolt = $"Assets/plantrip/{plantName}/models/default/projectile";
                        foreach (var strength in new[] { "projectile1", "projectile2", "projectile3", "projectile4" })
                        {
                            ForceLoop(bolt, strength);
                            ClearTransitions($"{bolt}/ac.controller", strength);
                        }
                    }
                    break;

                case "zoybeanpod":
                    // The pod grows through four stages: each transition leads into the next stage's loop; the last one opens the pod
                    // (-> idle, bulk default) and the controller starts the growth again.
                    RewireExit(controllerPath, "transition", "idle2");
                    RewireExit(controllerPath, "transition2", "idle3");
                    RewireExit(controllerPath, "transition3", "idle4");
                    ForceLoop(root, "idle", "idle2", "idle3", "idle4");
                    ClearTransitions(controllerPath, "idle2");
                    ClearTransitions(controllerPath, "idle3");
                    ClearTransitions(controllerPath, "idle4");
                    break;

                case "buttercup":
                    // The butter puddle: animation3 (30 frames) is its resting loop (the code plays it directly).
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/effects/butter", "animation3");
                    break;

                case "missile_toe":
                    // special (the launch) -> reload -> reload_idle (holds while she reloads; the controller ends it) -> [controller]
                    // reload_end -> idle (bulk default).
                    RewireExit(controllerPath, "special", "reload");
                    RewireExit(controllerPath, "reload", "reload_idle");
                    ForceLoop(root, "reload_idle");
                    ClearTransitions(controllerPath, "reload_idle");
                    // The missile's flight is a looping glow.
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "animation");
                    // The hit effect is the same 120-frame PAM as the flight: animation..animation3 are the falling meteor, animation4..6 the
                    // frost explosion (a ring, a cloud, a fade). The bulk default starts on "animation" and sends every clip back to it, so
                    // the blast only ever replayed the meteor. Start on the explosion, chain 4 -> 5 -> 6 and hold the faded last frame
                    // (the code removes the effect).
                    {
                        string hit = $"Assets/plantrip/{plantName}/models/default/projectile_hit/ac.controller";
                        SetDefaultState(hit, "animation4");
                        RewireExit(hit, "animation4", "animation5");
                        RewireExit(hit, "animation5", "animation6");
                        ClearTransitions(hit, "animation6");
                    }
                    break;

                case "devourbloom":
                    // attack_ready -> attack_ready_loop (holds open; the controller ends it with attack or attack_close -> idle);
                    // attack -> attack_end (OwnerDie removes her).
                    RewireExit(controllerPath, "attack_ready", "attack_ready_loop");
                    ForceLoop(root, "attack_ready_loop");
                    ClearTransitions(controllerPath, "attack_ready_loop");
                    RewireExit(controllerPath, "attack", "attack_end");
                    break;

                case "vamporcini":
                    // attack_start -> attack_loop (holds while the drain lasts; the controller ends it with attack_end) -> full_sleep ->
                    // sleep_end -> idle (bulk default).
                    RewireExit(controllerPath, "attack_start", "attack_loop");
                    ForceLoop(root, "attack_loop");
                    ClearTransitions(controllerPath, "attack_loop");
                    RewireExit(controllerPath, "attack_end", "full_sleep");
                    RewireExit(controllerPath, "full_sleep", "sleep_end");
                    break;

                case "sakura":
                    // attack_start -> attack_loop (holds while she slices; the controller ends it with attack_end -> idle, bulk default).
                    RewireExit(controllerPath, "attack_start", "attack_loop");
                    ForceLoop(root, "attack_loop");
                    ClearTransitions(controllerPath, "attack_loop");
                    break;

                case "electricblueberry":
                    // Only the first idle of the first stage is imported (idle1_1); every clip returns to it.
                    SetDefaultState(controllerPath, "idle1_1");
                    break;

                // ---- 2026-12-03 round ----
                case "guacodile":
                    // idle default (loops), attack (the spit) -> idle, special2 (the leap, the controller removes the
                    // plant on its start_motion event) -> idle (bulk default). The avocado pit's flight clip is a
                    // looping spin; the chewing croc is its own effect prefab (effects/chomp), a 12-frame loop.
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "animation");
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/effects/chomp", "special2_projectile");
                    break;

                case "bombegranate":
                    // The seed clusters it leaves behind (drawn by CC2's BombegranateSeeds from a copy of the plant's skin):
                    // seed_land -> seed_idle (loops until a zombie sets it off) -> [code] seed_attack. The bulk default would
                    // send seed_land to the plant's own idle.
                    ForceLoop(root, "seed_idle");
                    ClearTransitions(controllerPath, "seed_idle");
                    RewireExit(controllerPath, "seed_land", "seed_idle");
                    // 2026-12-04: the seeds are Bombegranates planted in a seed state (CC2 BombegranateBehaviorController): the controller
                    // plays seed_land; seed_attack carries an OwnerDie event (OwnerDieClips), so the spent seed removes itself.
                    break;

                case "laserbean":
                    // idle default, attack (one use_action at +5: the beam) -> idle (bulk default). The beam and its hit
                    // burst are effect prefabs (effects/beam, effects/beam_hit): one-shot clips, no loop.
                    break;

                case "ultomato":
                    // Stackable (1-3 stages, like Peapod's heads): idleN_1 (loops) and attackN_start -> attackN_loop (loops
                    // while the beam is on; the controller times it) -> [controller] attackN_end -> idleN_1, per stage N.
                    // The bulk default would send every one-shot back to stage 1's idle.
                    SetDefaultState(controllerPath, "idle1_1");
                    for (int stage = 1; stage <= 3; stage++)
                    {
                        ForceLoop(root, $"idle{stage}_1", $"attack{stage}_loop");
                        ClearTransitions(controllerPath, $"attack{stage}_loop");
                        RewireExit(controllerPath, $"attack{stage}_start", $"attack{stage}_loop");
                        RewireExit(controllerPath, $"attack{stage}_end", $"idle{stage}_1");
                    }
                    break;

                case "hurrikale":
                case "wasabiwhip":
                    // Hurrikale: idle default, attack -> idle (the plant is removed by OwnerDie before that). Wasabi Whip:
                    // idle default, attack..attack5 -> idle (bulk default); the controller starts the next one.
                    break;

                case "thymewarp":
                case "chilibean":
                    // 2026-12-04 round. Thyme Warp: idle default, attack -> idle (OwnerDie removes the plant before that). Chili Bean:
                    // idle only (no attack clip; the plant is removed from code).
                    break;

                case "homingthistle":
                case "slingpea":
                    // Idle default, attack -> idle. The projectile's default clip (animation / tier1, two frames) is the only one played
                    // and loops for as long as the shot flies (its default state has no exit transition).
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", plantName == "homingthistle" ? "animation" : "tier1");
                    break;

                case "hammeruit":
                    // idle1_1 (default, loops), idle1_2 and idle1_3 (the charged poses; loop, no exits: the controller picks them) and
                    // attack1..3 (-> idle1_1, the bulk default: a blow spends the charge).
                    break;

                // ---- 2026-12-04 round 6 ----
                case "sunbean":
                    // Idle only (no attack clip; the plant is removed from code).
                    break;

                case "lavaguava":
                    // 2026-12-04 (lava as a plant state): idle default; attack (131 frames, its tail from keyframe 91 has the lava pool
                    // composited under the eruption by PvZRipTools merge_effect_into_plant.py) exits INTO lava_loop (loops, no exit: the
                    // plant stays in it for the 12 s of the lava, the controller leaves it for lava_end). lava_end (the pool dies down)
                    // has no exit: it holds its last (empty) frame; an OwnerDie event on its second-to-last keyframe removes the plant.
                    RewireExit(controllerPath, "attack", "lava_loop");
                    ClearTransitions(controllerPath, "lava_loop", "lava_end");
                    ForceLoop(root, "lava_loop");
                    AddOwnerDieEvent($"{root}/lava_end/lava_end.anim");
                    break;

                case "blockoli":
                    // idle default -> [controller, a zombie in reach] attack_start (the smash, use_action +35) -> attack_loop (the
                    // florets stay shut while he cools down; loops, the controller ends it) -> [controller] attack_end -> idle (the
                    // bulk default). A new smash after the cooldown plays attack_start again from the loop.
                    RewireExit(controllerPath, "attack_start", "attack_loop");
                    ClearTransitions(controllerPath, "attack_loop");
                    ForceLoop(root, "attack_loop");
                    break;

                case "applemortar":
                    // Idle default, attack -> idle. The apple core's default clip (animation) is the only one played; it loops for the flight.
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "animation");
                    break;

                case "dartichoke":
                    // Idle default, attack -> idle (bulk default). Out of darts: reload_start -> reload_loop (the sad wait, loops; the controller
                    // ends it after PvZ2's DartichokeOutOfAmmoSadSeconds) -> [controller] reload_end -> idle (bulk default). The leaf's flight
                    // clip and the critical leaf's (effects/crit) are loops.
                    RewireExit(controllerPath, "reload_start", "reload_loop");
                    ClearTransitions(controllerPath, "reload_loop");
                    ForceLoop(root, "reload_loop");
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "animation");
                    break;

                case "grimrose":
                    // idle default -> [controller, a zombie in the lane] attack_start -> attack_loop (loops: the vine
                    // travels) -> [controller, after the vine's time] attack_end (the use_action is the kill) ->
                    // disappear (OwnerDie removes the plant). The bulk default would send every one-shot back to idle.
                    ForceLoop(root, "attack_loop");
                    ClearTransitions(controllerPath, "attack_loop");
                    RewireExit(controllerPath, "attack_start", "attack_loop");
                    RewireExit(controllerPath, "attack_end", "disappear");
                    break;

                // ---- 2026-12-04 round 7 ----
                case "puffball":
                    // Idle default, attack -> idle (bulk default; the OwnerDie event removes the plant before that).
                    break;

                case "boomberry":
                    // Idle default, attack -> idle (bulk default). The berry's flight clip loops for as long as the berry flies.
                    ForceLoop($"Assets/plantrip/{plantName}/models/default/projectile", "boomberry_projectile");
                    break;

                case "hotdate":
                    // idle (default, loops) and idle2 (the fresh pose the controller returns to; loops); the damage tiers damage / damage2 /
                    // damage3 do not have "idle" in their names, so the bulk import made them one-shots that exit to idle: they loop and hold
                    // instead (the controller picks the tier). "death" (the explosion) holds its last frame; OwnerDie removes the plant.
                    ForceLoop(root, "damage", "damage2", "damage3");
                    ClearTransitions(controllerPath, "damage", "damage2", "damage3", "death");
                    break;

                case "kiwibeast":
                    // Three stages. idle_stageN_ (default idle_stage1_, loops) -> attack_stageN (the stomp, use_action) -> back to idle_stageN_.
                    // Growth: growth_stage1 (1 -> 2) lands in idle_stage2_, growth_stage1_2 (1 -> 3) and growth_stage2 (2 -> 3) in idle_stage3_.
                    SetDefaultState(controllerPath, "idle_stage1_");
                    RewireExit(controllerPath, "attack_stage1", "idle_stage1_");
                    RewireExit(controllerPath, "attack_stage2", "idle_stage2_");
                    RewireExit(controllerPath, "attack_stage3", "idle_stage3_");
                    RewireExit(controllerPath, "growth_stage1", "idle_stage2_");
                    RewireExit(controllerPath, "growth_stage1_2", "idle_stage3_");
                    RewireExit(controllerPath, "growth_stage2", "idle_stage3_");
                    break;

                case "ghostpepper":
                    // idle (default) / idle_fade1 / idle_fade2 loop. idle -> [controller, a zombie in reach] attack_start (use_action: the haunt
                    // takes hold) -> attack_loop (loops while the haunt lasts; the controller ends it) -> [controller] attack_end -> idle. The
                    // _fade1 / _fade2 variants go the same way and end in their own idle. Fade_out (the burst, death_explosion marker, OwnerDie)
                    // holds its last frame.
                    ForceLoop(root, "attack_loop", "idle_fade1", "idle_fade2");
                    ClearTransitions(controllerPath, "attack_loop", "Fade_out");
                    RewireExit(controllerPath, "attack_start", "attack_loop");
                    RewireExit(controllerPath, "attack_start_fade1", "attack_loop");
                    RewireExit(controllerPath, "attack_start_fade2", "attack_loop");
                    RewireExit(controllerPath, "attack_end", "idle");
                    RewireExit(controllerPath, "attack_end_fade1", "idle_fade1");
                    RewireExit(controllerPath, "attack_end_fade2", "idle_fade2");
                    break;

                case "peanut":
                    // Two shots per cycle at full health and in the first damage tier ("attack" then
                    // "attack2"); the heavier tiers only have one attack clip. Each chain ends in
                    // that tier's own idle instead of the bulk default (tier-0 idle).
                    RewireExit(controllerPath, "attack", "attack2");
                    RewireExit(controllerPath, "attack2", "idle");
                    RewireExit(controllerPath, "attack_damage1", "attack2_damage1");
                    RewireExit(controllerPath, "attack2_damage1", "idle_damage1");
                    RewireExit(controllerPath, "attack_damage2", "idle_damage2");
                    RewireExit(controllerPath, "attack_damage3", "idle_damage3");
                    break;
            }
        }

        // An OwnerDie Animation Event (AnimationScripts.OwnerDie -> Plant.Die) on the second-to-last keyframe of a clip that the
        // sound bake does not visit (it only walks the PAM's own animations), e.g. a clip merged in from an effect.
        static void AddOwnerDieEvent(string clipPath)
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
            if (clip == null)
            {
                Debug.LogError($"[PvZBundleBuilder] Could not find clip {clipPath} for the OwnerDie event.");
                return;
            }
            var times = FrameTimes(clip);
            if (times.Length < 2) return;
            var events = AnimationUtility.GetAnimationEvents(clip).Where(e => e.functionName != "OwnerDie").ToList();
            events.Add(new AnimationEvent { time = times[times.Length - 2], functionName = "OwnerDie" });
            AnimationUtility.SetAnimationEvents(clip, events.ToArray());
            EditorUtility.SetDirty(clip);
            AssetDatabase.SaveAssets();
        }

        static void ForceNoLoop(string clipRoot, params string[] labels)
        {
            foreach (var label in labels)
            {
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{clipRoot}/{label}/{label}.anim");
                if (clip == null)
                {
                    Debug.LogError($"[PvZBundleBuilder] Could not find clip '{label}' under {clipRoot} to stop looping.");
                    continue;
                }
                var settings = AnimationUtility.GetAnimationClipSettings(clip);
                settings.loopTime = false;
                AnimationUtility.SetAnimationClipSettings(clip, settings);
                EditorUtility.SetDirty(clip);
            }
        }

        static void ForceLoop(string clipRoot, params string[] labels)
        {
            foreach (var label in labels)
            {
                string clipPath = $"{clipRoot}/{label}/{label}.anim";
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
                if (clip == null && File.Exists(clipPath))
                {
                    // Freshly written by the importer in this same run: the asset database has not seen it yet.
                    AssetDatabase.ImportAsset(clipPath, ImportAssetOptions.ForceSynchronousImport);
                    clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
                }
                if (clip == null)
                {
                    Debug.LogError($"[PvZBundleBuilder] Could not find clip '{label}' under {clipRoot} to force looping.");
                    continue;
                }
                var settings = AnimationUtility.GetAnimationClipSettings(clip);
                settings.loopTime = true;
                AnimationUtility.SetAnimationClipSettings(clip, settings);
                EditorUtility.SetDirty(clip);
            }
            AssetDatabase.SaveAssets();
        }

        static AnimatorState FindState(AnimatorController controller, string name)
        {
            foreach (var childState in controller.layers[0].stateMachine.states)
            {
                if (childState.state.name == name) return childState.state;
            }
            Debug.LogError($"[PvZBundleBuilder] AnimatorController '{controller.name}' is missing expected state '{name}'.");
            return null;
        }

        static void ClearTransitions(string controllerPath, params string[] stateNames)
        {
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
            if (controller == null)
            {
                Debug.LogError($"[PvZBundleBuilder] Could not load AnimatorController at {controllerPath}");
                return;
            }
            foreach (var name in stateNames)
            {
                var state = FindState(controller, name);
                if (state == null) continue;
                foreach (var t in state.transitions) state.RemoveTransition(t);
            }
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
        }

        // Replaces a one-shot state's exit transition with a single exit-time transition to `to`.
        static void RewireExit(string controllerPath, string from, string to)
        {
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
            if (controller == null)
            {
                Debug.LogError($"[PvZBundleBuilder] Could not load AnimatorController at {controllerPath}");
                return;
            }
            var fromState = FindState(controller, from);
            var toState = FindState(controller, to);
            if (fromState == null || toState == null) return;

            foreach (var t in fromState.transitions) fromState.RemoveTransition(t);
            var transition = fromState.AddTransition(toState);
            transition.hasExitTime = true;
            transition.exitTime = 1f;
            transition.duration = 0f;
            transition.hasFixedDuration = true;
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
        }

        static void SetStateSpeed(string controllerPath, string stateName, float speed)
        {
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
            var state = controller != null ? FindState(controller, stateName) : null;
            if (state == null)
            {
                Debug.LogError($"[PvZBundleBuilder] No state '{stateName}' in {controllerPath}");
                return;
            }
            state.speed = speed;
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
        }

        static void SetDefaultState(string controllerPath, string stateName)
        {
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
            if (controller == null)
            {
                Debug.LogError($"[PvZBundleBuilder] Could not load AnimatorController at {controllerPath}");
                return;
            }

            var stateMachine = controller.layers[0].stateMachine;
            AnimatorState found = null;
            foreach (var childState in stateMachine.states)
            {
                if (childState.state.name == stateName)
                {
                    found = childState.state;
                    break;
                }
            }

            if (found == null)
            {
                Debug.LogError($"[PvZBundleBuilder] {controllerPath} is missing expected state '{stateName}'.");
                return;
            }

            stateMachine.defaultState = found;
            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
        }

        // Rebuild-only, like BuildBambooSpartanBundle - Tumbleweed was already
        // imported by ImportAndBuildAllRipped, this just fixes its Animator
        // defaults and (re)tags/builds the bundle from current project state.
        public static void BuildTumbleweedBundle()
        {
            const string outputDir = "D:/PvZ2RipTest/bundles";

            FixTumbleweedAnimatorControllers();

            TagPlantBundle("pvztumbleweedbundle", "tumbleweed",
                hasProjectile: true, hasImpact: true, hasSeedPacket: true);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Directory.CreateDirectory(outputDir);

            var manifest = BuildPipeline.BuildAssetBundles(
                outputDir,
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);

            if (manifest == null)
            {
                Debug.LogError("[PvZBundleBuilder] BuildAssetBundles failed - manifest is null.");
                EditorApplication.Exit(1);
                return;
            }

            Debug.Log($"[PvZBundleBuilder] Built tumbleweed bundle -> {outputDir}/pvztumbleweedbundle");
            EditorApplication.Exit(0);
        }

        // Tumbleweed's Torchwood ignition (2026-12-04): adds the "fire" effect (TUMBLEWEED_FIRE_EFFECT, plants.json "effects",
        // ripped with `rip_plant.py --effects-only TUMBLEWEED`) and the lit ball's looping clip (animation4: loop, no exit
        // transition, the rolling whooshes) to the EXISTING bundle WITHOUT ImportPlantFull (the released seed card, the plant
        // clips and their baked sounds stay as they are - a re-import would copy export_all's raw 141x134 icon over the card).
        // Output goes to build_outdir.txt's first line when that file exists, else D:/PvZ2RipTest/bundles.
        public static void BuildTumbleweedFireBundle()
        {
            string outputDir = "D:/PvZ2RipTest/bundles";
            const string outputDirFile = "D:/PvZ2RipTest/build_outdir.txt";
            if (File.Exists(outputDirFile))
            {
                var firstLine = File.ReadAllLines(outputDirFile).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
                if (!string.IsNullOrEmpty(firstLine)) outputDir = firstLine;
            }

            var effectNames = PvZRipImporter.ImportPlantEffects("tumbleweed", "D:/PvZ2RipTest/export_all/TUMBLEWEED", 30f);
            if (effectNames.Count == 0)
            {
                Debug.LogError("[PvZBundleBuilder] BuildTumbleweedFireBundle: no effects exported under export_all/TUMBLEWEED/effects.");
                EditorApplication.Exit(1);
                return;
            }

            FixTumbleweedAnimatorControllers();
            ClearTransitions("Assets/plantrip/tumbleweed/models/default/projectile/ac.controller", "animation3", "animation4");
            ApplyHandBakedSounds("tumbleweed");

            TagPlantBundle("pvztumbleweedbundle", "tumbleweed",
                hasProjectile: true, hasImpact: true, hasSeedPacket: true, effectNames: effectNames);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Directory.CreateDirectory(outputDir);

            var members = AssetDatabase.GetAssetPathsFromAssetBundle("pvztumbleweedbundle");
            Debug.Log($"[PvZBundleBuilder] pvztumbleweedbundle: {members.Length} members, effects: {string.Join(", ", effectNames)}");
            var manifest = BuildPipeline.BuildAssetBundles(
                outputDir,
                new[] { new AssetBundleBuild { assetBundleName = "pvztumbleweedbundle", assetNames = members } },
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);

            if (manifest == null)
            {
                Debug.LogError("[PvZBundleBuilder] BuildAssetBundles failed - manifest is null.");
                EditorApplication.Exit(1);
                return;
            }

            Debug.Log($"[PvZBundleBuilder] Built tumbleweed bundle -> {outputDir}/pvztumbleweedbundle");
            EditorApplication.Exit(0);
        }

        // First-time import + build for Iceweed - real PvZ2 rip, never imported before, same
        // fresh-import-then-fix-in-code approach as Endurian/Celery Stalker. No projectile/
        // projectile_hit passed (Plant Food's sawblade effect is out of scope - this mod doesn't
        // implement Plant Food at all, same as Celery Stalker's own plantfood* clips being
        // imported-but-left-unused rather than wired up).
        public static void BuildIceweedBundle()
        {
            const float sampleRate = DefaultSampleRate;
            const string plantName = "iceweed";
            const string framesDir = "D:/PvZ2RipTest/export_all/ICEWEED/frames";
            const string soundsDir = "D:/PvZ2RipTest/export_all/ICEWEED/sounds";
            const string seedPacketPng = "D:/PvZ2RipTest/export_all/ICEWEED/seedpacket/SPR_SeedPacket_Iceweed.png";
            const string outputDir = "D:/PvZ2RipTest/bundles";

            PvZRipImporter.ImportPlantFull(plantName, framesDir, soundsDir, null, null, seedPacketPng, sampleRate);

            string modelsRoot = $"Assets/plantrip/{plantName}/models/default";
            FixIceweedAnimatorController($"{modelsRoot}/plant/ac.controller");

            TagPlantBundle("pvziceweedbundle", plantName, hasProjectile: false, hasImpact: false, hasSeedPacket: true);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Directory.CreateDirectory(outputDir);

            var manifest = BuildPipeline.BuildAssetBundles(
                outputDir,
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);

            if (manifest == null)
            {
                Debug.LogError("[PvZBundleBuilder] BuildAssetBundles failed - manifest is null.");
                EditorApplication.Exit(1);
                return;
            }

            Debug.Log($"[PvZBundleBuilder] Built iceweed bundle -> {outputDir}/pvziceweedbundle");
            EditorApplication.Exit(0);
        }

        // Iceweed's real rip has no "idle"/"loop"-named default and no separate attack_loop
        // state the way Celery Stalker does - just stage1_idle1/stage1_idle2 (a visual-variety
        // pair, only stage1_idle1 is actually used - see IceweedBehaviorController's own comment)
        // and a single one-shot stage1_attack "poke" clip. Two fixes needed:
        //   (1) stage1_attack forced to loop, so IceweedBehaviorController's single PlayAnimation
        //       call at the start of an attack keeps it visually poking for as long as a zombie
        //       remains, instead of playing once and auto-returning to idle after ~1 frame while
        //       the plant keeps dealing damage every tick underneath a now-idle-looking sprite.
        //   (2) default state forced to stage1_idle1 - the bulk importer's "idle" fallback only
        //       matches a state literally named "idle", so without this it silently defaults to
        //       whichever label the manifest happened to list first (stage1_idle1 as of this
        //       writing, but by accident, not by any rule this fix can rely on).
        // stage1_idle2, every stage2_* tier, and every stage1_pf_*/stage2_pf_* Plant Food clip
        // are imported but deliberately left alone, same as Celery Stalker's own unused
        // plantfood* states - this mod doesn't implement Plant Food or the stage2 upgrade tier.
        static void FixIceweedAnimatorController(string controllerPath)
        {
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
            if (controller == null)
            {
                Debug.LogError($"[PvZBundleBuilder] Could not load Iceweed's AnimatorController at {controllerPath}");
                return;
            }

            var stateMachine = controller.layers[0].stateMachine;
            var statesByName = new Dictionary<string, AnimatorState>();
            foreach (var childState in stateMachine.states)
            {
                statesByName[childState.state.name] = childState.state;
            }

            if (!statesByName.TryGetValue("stage1_attack", out var attackState))
            {
                Debug.LogError("[PvZBundleBuilder] Iceweed AnimatorController is missing expected state 'stage1_attack'.");
            }
            else
            {
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(
                    "Assets/plantrip/iceweed/models/default/plant/stage1_attack/stage1_attack.anim");
                if (clip == null)
                {
                    Debug.LogError("[PvZBundleBuilder] Could not find Iceweed clip 'stage1_attack' to force looping.");
                }
                else
                {
                    var settings = AnimationUtility.GetAnimationClipSettings(clip);
                    settings.loopTime = true;
                    AnimationUtility.SetAnimationClipSettings(clip, settings);
                }

                // A looping clip has no exit time to auto-return from, so the bulk importer's
                // one-shot exit-time transition (attack -> bulk default, added before this fix
                // ever ran) needs clearing - IceweedBehaviorController itself calls
                // PlayAnimation(IdleState) explicitly once no zombie remains instead.
                foreach (var t in attackState.transitions)
                {
                    attackState.RemoveTransition(t);
                }
            }

            if (statesByName.TryGetValue("stage1_idle1", out var idleState))
            {
                stateMachine.defaultState = idleState;
            }
            else
            {
                Debug.LogError("[PvZBundleBuilder] Iceweed AnimatorController is missing expected state 'stage1_idle1'.");
            }

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();
        }

        // ------------------------------------------------------------------------------------
        // Frame-driven sound events.
        //
        // PvZRipTools/plant_sounds.py derives, from the PvZ2 data itself, which sound fires on
        // which frame of which animation (PlaySample commands in the PAM -> GLOBAL_DATA.BNK
        // events -> WEM ids) and writes D:/PvZ2RipTest/export_all/<NAME>/sounds_manifest.json
        // ("frame" = offset inside the label = index of the exported frame, one layer per Play
        // action, "pick" = the one sound a baked event uses). Here each layer becomes ONE
        // "PlaySound" Animation Event (AnimationScripts.PlaySound, clip as the object reference)
        // on that clip's own keyframe time for that frame - so it follows the game's animation
        // speed settings by construction, with no code-side timers or fps maths.
        //
        // Idempotent: it first removes every PlaySound/PlaySoundEvent event on the clips the
        // manifest covers, so re-running never stacks duplicates and hand-assigned events that
        // disagree with the PAM get replaced. Any OTHER event (e.g. ExecuteAttack) is left alone.
        // Safe on an already-imported, hand-tuned plant: it only touches Animation Events.
        // ------------------------------------------------------------------------------------
        [Serializable] class SndLayer { public int[] sounds; public int pick; }
        [Serializable] class SndEvent { public int frame; public string sample; public SndLayer[] layers; }
        [Serializable] class SndAction { public int frame; public string command; }
        [Serializable] class SndAnimation { public string label; public int frames; public SndEvent[] events; public SndAction[] actions; }

        // Plants whose action clips also get an "ExecuteAttack" Animation Event on every PAM
        // use_action / use_special frame of the clips the predicate accepts (the throw / launch /
        // sun-spawn frame). CustomPlantBehaviorController.OnAnimationAttackEvent does the plant's
        // action from it, so it follows the game speed instead of a code timer.
        // Opt-in on purpose: shipped plants keep their clips untouched.
        static readonly Dictionary<string, Func<string, bool>> LaunchEventPlants = new Dictionary<string, Func<string, bool>>
        {
            // ---- batch 11 (2027-01-01) ----
            { "caulipower", l => l == "attack" },
            { "rotorutabaga", l => l == "attack" },
            { "redstinger", l => l == "attack1" || l == "attack2" },
            { "goopeashooter", l => l == "attack" },
            { "parsnip", l => l == "attack" },
            { "solar_tomato", l => l == "attack" },
            { "shrinking_violet", l => l == "attack" },
            { "turkeypult", l => l == "attack" },
            { "meteorflower", l => l == "attack" },
            { "electricpeel", l => l == "attack" },
            // ---- 2026-12-08 round (night 2) ----
            { "cornfettipopper", l => l == "attack" },
            { "akee", l => l == "attack" },
            { "grapeshot", l => l == "attack" },
            { "empeach", l => l == "attack" },
            { "lemonaid", l => l == "sungenerate" || l == "healing" },
            { "perfshroom", l => l == "attack" },
            { "phatbeets", l => l == "attack" },
            { "thornwhip", l => l.StartsWith("attack") },
            { "magnifying_grass", l => l.StartsWith("attack") },
            { "voltsnapdragon", l => l == "attack_start" },
            { "znakelily", l => l == "attack" },
            { "dusklobber", l => l == "attack" },
            // Two shots per cycle: "attack" then "attack2", each with its own use_action; the
            // damage tiers have their own attack clips ("attack_damage1", ...).
            { "peanut", l => l.StartsWith("attack") },
            // One clip pair per head count: "attack", "attack 2".."attack 5" (note the space), each with
            // one use_actionN marker per head -> one ExecuteAttack per head.
            { "peapod", l => l.StartsWith("attack") },
            // Three sun pulses in the one "attack" clip (use_action at +20/+29/+38).
            { "goldbloom", l => l == "attack" },
            { "primal_sunflower", l => l == "special" },
            // Instant plants: the one use_action is the moment the blast / chill / stall lands.
            { "chillypepper", l => l == "attack" },
            // Three attack variants (attack, attack2, attack3), each with its own use_action at +12.
            { "bombegranate", l => l.StartsWith("attack") },
            // Stallia marks its moment with a "freeze" command instead (see ExtraLaunchCommands).
            { "stallia", l => l == "attack" },
            // One use_action (+16, the barrels spinning up) in a 31-frame clip; ExtraLaunchOffsets turns it
            // into a short stream. attack_stage2 is the Plant Food look and stays unused.
            { "megagatling", l => l == "attack" },
            // Fire Peashooter: one use_action at +16 of the 31-frame attack clip (the pea leaves the mouth).
            // FirePeashooterBehaviorController spawns the pea from OnAnimationAttackEvent, so the bundle
            // and the DLL that does this ship together.
            { "firepeashooter", l => l == "attack" },
            // 2026-11-23 round (Primal Peashooter, Snapdragon, Aloe, Primal Potato Mine, Spring Bean).
            // Primal Peashooter: one use_action at +16 of the 31-frame attack clip (the rock pea leaves the mouth).
            { "primal_peashooter", l => l == "attack" },
            // Snapdragon: one use_action at +19 of the 41-frame attack clip (the breath).
            { "snapdragon", l => l == "attack" },
            // Aloe: one use_action at +13 of the 38-frame attack clip (the heal).
            { "aloe", l => l == "attack" },
            // Primal Potato Mine: no use_action; the blast is the frame of its Attack_Explode sample (ExtraLaunchSamples).
            { "primal_potatomine", l => l == "attack" },
            // Spring Bean: no marker at all; the spring-up frame is hand-picked (ExtraLaunchFrames) on attack2.
            { "springbean", l => l == "attack2" },
            // 2026-11-25 round (Chard Guard, Nightshade, Cold Snapdragon, Stunion; Sweet Potato is a plain wall).
            // Chard Guard: the shove is the use_action at +6 of each attack_flip_leavesN clip.
            { "chardguard", l => l.StartsWith("attack_flip") },
            // Nightshade: one use_action at +40 of the 95-frame attack clip (the petals landing).
            { "nightshade", l => l == "attack" },
            // Cold Snapdragon: one use_action at +11 of the 42-frame attack clip (the breath).
            { "cold_snapdragon", l => l == "attack" },
            // Stunion: one use_special at +30 of the 95-frame attack clip (the burp that stalls).
            { "stunion", l => l == "attack" },
            // 2026-11-26 round (Sourshot, Pepperpult).
            // Sourshot: attack_start (wind-up) -> attack_loop (two use_actions, +3 and +11: two shots) -> attack_end.
            { "sourshot", l => l == "attack_loop" },
            // Pepperpult: one use_action at +13 of the 60-frame attack clip (the pepper leaves the pult).
            { "pepperpult", l => l == "attack" },
            // 2026-11-26 night round (Pea Vine, Electric Peashooter).
            // Pea Vine: one use_action at +14 of the 37-frame attack clip (ExtraLaunchOffsets adds the second pea).
            { "pvine", l => l == "attack" },
            // Electric Peashooter: one use_action at +38 of the 71-frame attack clip (the electro ball leaves).
            { "electric_peashooter", l => l == "attack" },
            // Snap Pea: every marker of the three bite clips and the spit is an ExecuteAttack event, in clip order
            // (SnapPeaBehaviorController counts them): burrow_attack01 = 3 use_action (peas) + eat_action (swallow),
            // burrow_attack02 = 3 use_action (peas, for zombies it cannot eat), burrow_attack03 = eat_action only,
            // head_fire = fire_action (the head leaves).
            { "snappea", l => l == "burrow_attack01" || l == "burrow_attack02" || l == "burrow_attack03" || l == "head_fire" },
            // 2026-12-03 round (Guacodile): "attack" has one use_action at +35 (the pit leaves the mouth); "special2" (the
            // self-launching leap) has a start_motion at +9, the moment the croc leaves the tile.
            { "guacodile", l => l == "attack" || l == "special2" },
            // Hurrikale: one use_action at +13 of the 84-frame attack clip (the gust).
            { "hurrikale", l => l == "attack" },
            // Wasabi Whip: one use_special at +4 of each of the five whip clips (attack3 has a second at +9).
            { "wasabiwhip", l => l.StartsWith("attack") },
            // Grimrose: one use_action at +17 of the 42-frame attack_end clip (the vine takes the zombie).
            { "grimrose", l => l == "attack_end" },
            // Laser Bean: one use_action at +5 of the 20-frame attack clip (the beam leaves).
            { "laserbean", l => l == "attack" },
            // 2026-12-04 round. Thyme Warp: one use_action at +0 of the 212-frame attack clip (the rewind starts). Homing Thistle: +19 of
            // the 56-frame attack clip (the spike leaves). Sling Pea: +26 of the 76-frame attack clip (the five peas leave). Hammeruit:
            // +28 of each of attack1..3 (the hammer lands).
            { "thymewarp", l => l == "attack" },
            { "homingthistle", l => l == "attack" },
            { "slingpea", l => l == "attack" },
            { "hammeruit", l => l.StartsWith("attack") },
            // 2026-12-04 round 6. Blockoli: one use_action at +35 of the 57-frame attack_start clip (the smash). Apple Mortar: +24 of the
            // 47-frame attack clip (the cores leave). Lava Guava: use_special +66 (the eruption) and spawn_lava +91 (the lava, see
            // ExtraLaunchCommands) of the 131-frame attack clip. Dartichoke: +32 of the 62-frame attack clip (the dart leaves).
            { "blockoli", l => l == "attack_start" },
            { "applemortar", l => l == "attack" },
            { "lavaguava", l => l == "attack" },
            { "dartichoke", l => l == "attack" },
            // 2026-12-04 round 7. Puffball: no marker in the PAM, the burst frame is hand-picked (ExtraLaunchFrames). Boomberry: the berry leaves
            // on the use_action of the "attack" clip. Hot Date: no marker, the blast frame of "death" is hand-picked (ExtraLaunchFrames). Kiwi Beast:
            // one use_action per stage-attack clip (the stomp). Ghost Pepper: use_action of attack_start* (the haunt takes hold) and the
            // death_explosion command of Fade_out (see ExtraLaunchCommands).
            { "puffball", l => l == "attack" },
            { "boomberry", l => l == "attack" },
            { "hotdate", l => l == "death" },
            { "kiwibeast", l => l.StartsWith("attack_stage") },
            { "ghostpepper", l => l.StartsWith("attack_start") || l == "Fade_out" },
            // 2026-12-06 round (the next 15 plants): the use_action / use_special of the attack clips. Headbutter Lettuce: attack and attack2
            // (his two bashes). Bowling Bulb: special, special2, special3 (the three bulbs). Sakura, Sweetheart Snare, Vamporcini and Missile Toe
            // have none (their effects are timed by their controllers).
            { "hocus_crocus", l => l == "attack" },
            { "headbutter_lettuce", l => l.StartsWith("attack") },
            { "electricblueberry", l => l == "attack" },
            { "boingsetta", l => l == "attack" },
            { "citron", l => l == "attack" },
            { "dandelion", l => l == "attack" },
            { "bowlingbulb", l => l.StartsWith("special") },
            { "buttercup", l => l == "attack" },
            { "coconutcannon", l => l == "attack" },
            { "devourbloom", l => l == "attack" },
            { "lightningreed", l => l == "attack" },
        };

        // Plants whose launch events come ONLY from the listed PAM commands (not from use_action*/use_special).
        static readonly Dictionary<string, string[]> ExclusiveLaunchCommands = new Dictionary<string, string[]>
        {
            { "snappea", new[] { "use_action", "eat_action", "fire_action" } },
            { "guacodile", new[] { "use_action", "start_motion" } },
        };

        // Plants whose launch moment is the frame of a PlaySample event (the PAM has no use_action there):
        // plant -> substring of the sample name. Every PlaySample of the clip whose name contains it gets an
        // ExecuteAttack event on the same frame (Primal Potato Mine: "Play_Plant_PrimalPotatoMine_Attack_Explode").
        static readonly Dictionary<string, string> ExtraLaunchSamples = new Dictionary<string, string>
        {
            { "primal_potatomine", "Attack_Explode" },
        };

        // Plants whose PAM has neither a marker nor a sample on the moment that matters: plant -> (clip label ->
        // clip-relative frame), picked from the art. Spring Bean attack2 (65 frames): the stem is fully
        // extended from about frame 9 (bean airborne), that is where the zombie is thrown.
        static readonly Dictionary<string, Dictionary<string, int>> ExtraLaunchFrames =
            new Dictionary<string, Dictionary<string, int>>
        {
            // Electric Peel: no marker on "attack"; the peel leaves his hands at +20.
            { "electricpeel", new Dictionary<string, int> { { "attack", 20 } } },
            { "springbean", new Dictionary<string, int> { { "attack2", 9 } } },
            // Puffball: the "attack" clip (17 frames) flashes white from frame 12, the cloud bursts there (frame 11 = the swelling's last).
            { "puffball", new Dictionary<string, int> { { "attack", 11 } } },
            // Hot Date: the "death" clip (26 frames) - the fireball fills the picture on frame 4, that is where the lane burns.
            { "hotdate", new Dictionary<string, int> { { "death", 4 } } },
        };

        // Plants whose PAM names the launch moment with a command other than use_action*/use_special.
        // plant -> extra command name (Stallia: "freeze", the frame the stall takes hold).
        static readonly Dictionary<string, string> ExtraLaunchCommands = new Dictionary<string, string>
        {
            { "stallia", "freeze" },
            // Red Stinger's PAM names its firing frames use_attack.
            { "redstinger", "use_attack" },
            // Lava Guava: the puddle appears on the PAM's spawn_lava command (+91), after the eruption (use_special, +66).
            { "lavaguava", "spawn_lava" },
            // Ghost Pepper: the blast of Fade_out is the PAM's death_explosion command (+32).
            { "ghostpepper", "death_explosion" },
        };

        // Plants that fire several times per clip although the PAM only marks one frame: each offset is
        // added to the clip's EARLIEST marker and gets its own ExecuteAttack event (the marker itself
        // is offset 0). Mega Gatling: the PAM's single use_action is at +16 of its 31-frame attack clip,
        // where the barrels spin; 5 shots 3 frames (0.1 s at 30 fps) apart -> frames 16, 19, 22, 25, 28.
        // MegaGatlingBehaviorController.ShotsPerVolley must match the count here.
        static readonly Dictionary<string, int[]> ExtraLaunchOffsets = new Dictionary<string, int[]>
        {
            { "megagatling", new[] { 0, 3, 6, 9, 12 } },
            // Pea Vine fires two peas per cycle (PvZ2 has two identical projectile actions): +14 and +20 of the attack clip.
            // PVineBehaviorController.PeasPerVolley must match the count here.
            { "pvine", new[] { 0, 6 } },
        };

        // Plants whose clip also gets an "OwnerDie" Animation Event on its second-to-last keyframe
        // (AnimationScripts.OwnerDie -> Plant.Die): an instant plant that removes itself when its
        // animation has played out. plant -> clip label.
        static readonly Dictionary<string, string> OwnerDieClips = new Dictionary<string, string>
        {
            { "empeach", "attack" },
            { "grapeshot", "attack" },
            { "perfshroom", "attack" },
            { "goldbloom", "attack" },
            { "chillypepper", "attack" },
            // A trailing * matches every clip whose label starts with the text before it.
            { "bombegranate", "attack*,seed_attack" },
            { "stallia", "attack" },
            // Primal Potato Mine: the potato is spent when its attack clip ends (the blast is an ExecuteAttack event).
            { "primal_potatomine", "attack" },
            // 2026-11-25 round: Stunion is spent when its burp has played out. (Nightshade and Chard Guard are never removed.)
            { "stunion", "attack" },
            // 2026-12-03 round: Hurrikale is spent when its gust has played out; Grimrose when it has withered away.
            { "hurrikale", "attack" },
            { "grimrose", "disappear" },
            // 2026-12-04 round: Thyme Warp is spent when its 7 s rewind animation has played out.
            { "thymewarp", "attack" },
            // 2026-12-04 round 7: Puffball is spent when its burst has played out; Hot Date and Ghost Pepper when their explosions have.
            { "puffball", "attack" },
            { "hotdate", "death" },
            { "ghostpepper", "Fade_out" },
            // 2026-12-06 round: Devour Bloom is spent when her bite has played out.
            { "devourbloom", "attack_end" },
            // (Lava Guava: its OwnerDie sits on lava_end, added by ApplyPlantAnimatorFixes - that clip has no sound manifest entry.)
        };

        static bool MatchesClipLabel(string pattern, string label)
        {
            return pattern.EndsWith("*") ? label.StartsWith(pattern.TrimEnd('*')) : pattern == label;
        }

        // PvZ2's data runs at 30 fps (e.g. Peanut's two attack clips are 19 + 21 frames = 1.33 s =
        // exactly its 1.30-1.33 s shot cooldown); the older plants here were imported at 12 fps,
        // which stretches those clips 2.5x (Dusk Lobber's 45-frame attack = 3.75 s against a 3 s
        // launch rate). Plants listed here keep PvZ2's own timing instead.
        // The clip sample rate for every plant that is not listed below: PvZ2's own 30 fps. (It used to be 12, which
        // played PvZ2's animation 2.5x slow; flipped to 30 on 2026-12-06. The list below is now only for exceptions.)
        const float DefaultSampleRate = 30f;

        static readonly Dictionary<string, float> SampleRateOverrides = new Dictionary<string, float>
        {
            // ---- batch 11 (2027-01-01) ----
            { "toadstool", 30f },
            { "caulipower", 30f },
            { "rotorutabaga", 30f },
            { "redstinger", 30f },
            { "goopeashooter", 30f },
            { "impear", 30f },
            { "parsnip", 30f },
            { "strawburst", 30f },
            { "electriccurrant", 30f },
            { "solar_tomato", 30f },
            { "shrinking_violet", 30f },
            { "turkeypult", 30f },
            { "heathseeker", 30f },
            { "meteorflower", 30f },
            { "electricpeel", 30f },
            { "primal_wallnut", 30f },
            { "peanut", 30f },
            { "peapod", 30f },
            { "primal_sunflower", 30f },
            { "goldbloom", 30f },
            { "chillypepper", 30f },
            { "bombegranate", 30f },
            { "explodeonut", 30f },
            { "stallia", 30f },
            { "megagatling", 30f },
            // The original CC2 plants, re-exported 2026-11-22: they were first imported at 12 fps, which
            // runs PvZ2's 30 fps animation 2.5x slow and jerky (Fire Peashooter's 31-frame attack = 2.6 s).
            { "firepeashooter", 30f },
            { "bamboospartan", 30f },
            { "endurian", 30f },
            { "celerystalker", 30f },
            { "tumbleweed", 30f },
            { "iceweed", 30f },
            // Dusk Lobber: 45-frame attack = 3.75 s at 12 fps against a 3 s launch rate (1.5 s now).
            { "dusklobber", 30f },
            // 2026-11-23 round: PvZ2's own 30 fps.
            { "primal_peashooter", 30f },
            { "snapdragon", 30f },
            { "aloe", 30f },
            { "primal_potatomine", 30f },
            { "springbean", 30f },
            // 2026-11-25 round: PvZ2's own 30 fps.
            { "chardguard", 30f },
            { "nightshade", 30f },
            { "sweetpotato", 30f },
            { "cold_snapdragon", 30f },
            { "stunion", 30f },
            // 2026-11-26 round: PvZ2's own 30 fps.
            { "sourshot", 30f },
            { "pepperpult", 30f },
            // 2026-11-26 night round.
            { "pvine", 30f },
            { "electric_peashooter", 30f },
            { "snappea", 30f },
            // 2026-11-28 round: PvZ2's own 30 fps.
            { "infinut", 30f },
            // 2026-12-03 round: PvZ2's own 30 fps.
            { "guacodile", 30f },
            { "hurrikale", 30f },
            { "wasabiwhip", 30f },
            { "grimrose", 30f },
            { "laserbean", 30f },
            { "ultomato", 30f },
            // 2026-12-04 round: PvZ2's own 30 fps.
            { "thymewarp", 30f },
            { "chilibean", 30f },
            { "homingthistle", 30f },
            { "slingpea", 30f },
            { "hammeruit", 30f },
            // 2026-12-04 round 6: PvZ2's own 30 fps.
            { "sunbean", 30f },
            { "blockoli", 30f },
            { "applemortar", 30f },
            { "lavaguava", 30f },
            { "dartichoke", 30f },
            // 2026-12-04 round 7: PvZ2's own 30 fps.
            { "puffball", 30f },
            { "boomberry", 30f },
            { "hotdate", 30f },
            { "kiwibeast", 30f },
            { "ghostpepper", 30f },
        };

        // Plants whose export folder has projectile/projectile_hit art that the shipped bundle must NOT
        // contain (Iceweed: the Plant Food saw is out of scope, the original bundle never had it).
        // Plant clip labels that are NOT imported (no sprites, clip or Animator state), because nothing in the mod
        // can ever play them - they only cost bundle size. Check the plant's C# definition and the controller
        // fixes before adding to this list; every Fix* method must not reference an excluded label.
        // Endurian: "armor"/"armor2" are the Plant Food armour look (Replanted never triggers Plant Food) and the
        // undamaged attack_start/attack_loop/attack_end use that same armoured art - Endurian.cs only plays
        // idle/idle2/idle3 and attack_start_damage[N]/attack_end_damage[N] (attack_loop_damage[N] via the
        // controller exit transition). ~60 of the ~65 MB of source PNGs.
        static readonly Dictionary<string, string[]> ExcludedPlantLabels = new Dictionary<string, string[]>
        {
            // ---- batch 11 (2027-01-01): no Plant Food or water clips ----
            { "toadstool", new[] { "idle_plantfood", "pantfood_grab", "plantfood", "plantfood_end", "plantfood_loop chew", "plantfood_open_loop", "plantfood_swallow", "water" } },
            { "caulipower", new[] { "plantfood_end", "plantfood_loop", "plantfood_loop2", "plantfood_start", "water" } },
            { "redstinger", new[] { "end_plantfood1", "end_plantfood2", "end_plantfood3", "loop_plantfood1", "loop_plantfood2", "loop_plantfood3", "plantfood1", "plantfood2", "plantfood3", "water" } },
            { "impear", new[] { "plantfood", "water" } },
            { "parsnip", new[] { "plantfood_end", "plantfood_pop", "plantfood_run", "water" } },
            { "strawburst", new[] { "plantfood", "plantfood_off", "plantfood_on", "water" } },
            { "electriccurrant", new[] { "plantfood_end", "plantfood_loop", "plantfood_start", "water" } },
            { "shrinking_violet", new[] { "plantfood", "water" } },
            { "turkeypult", new[] { "plantfood_end", "plantfood_loop", "plantfood_start", "water" } },
            { "heathseeker", new[] { "water" } },
            { "rotorutabaga", new[] { "plantfood_on", "water" } },
            { "goopeashooter", new[] { "plantfood", "water" } },
            { "meteorflower", new[] { "plantfood", "recover_end", "recover_loop", "recover_start", "water" } },
            { "electricpeel", new[] { "attack_plantfood", "plantfood", "plantfood1", "water" } },
            // ---- 2026-12-08 round (night 2) ----
            { "cornfettipopper", new[] { "plantfood", "water" } },
            { "empeach", new[] { "plantfood", "water" } },
            { "lemonaid", new[] { "plantfood", "recover", "recover2", "water" } },
            { "perfshroom", new[] { "water" } },
            { "phatbeets", new[] { "plantfood", "water" } },
            { "thornwhip", new[] { "plantfood", "water" } },
            { "magnifying_grass", new[] { "plantfood_on", "plantfood", "plantfood_off", "water" } },
            { "pyroak", new[] { "plantfood", "water" } },
            { "akee", new[] { "plantfood", "water" } },
            { "banana", new[] { "plantfood", "water" } },
            { "jackolantern", new[] { "water", "idle_zen", "idle2_zen" } },
            { "znakelily", new[] { "plantfood", "water" } },
            { "voltsnapdragon", new[] { "plantfood", "water" } },
            { "zoybeanpod", new[] { "water" } },
            { "endurian", new[] { "armor", "armor2", "attack_start", "attack_loop", "attack_end" } },
            // 2026-11-25 round (Nightshade is imported with ALL its PAM clips): only what the mod can play.
            // Chard Guard: the "idle2_*"/"idle3_*" fidgets (idle3 snores, with a voice line that would repeat on every loop) and the tube pose.
            { "chardguard", new[] { "idle2_leaves3", "idle2_leaves2", "idle2_leaves1", "idle2_leaves0", "idle3_leaves3", "idle3_leaves2", "idle3_leaves1", "idle3_leaves0", "water" } },
            { "sweetpotato", new[] { "idle2", "idle2_damage", "idle2_damage2", "idle2_damage3", "plantfood", "water" } },
            { "cold_snapdragon", new[] { "idle2", "idle3", "plantfood", "water" } },
            { "stunion", new[] { "idle2", "plantfood_on", "plantfood", "plantfood_off", "water" } },
            // 2026-11-26 round: only what the mod can play (no Plant Food, no tube pose, no idle fidgets).
            { "sourshot", new[] { "idle2", "pf", "water" } },
            { "pepperpult", new[] { "idle2", "idle3", "plantfood", "water" } },
            // 2026-11-26 night round: no Plant Food, no tube pose.
            { "pvine", new[] { "idle2", "idle3", "plantfood_start", "plantfood_loop", "plantfood_end", "water" } },
            { "electric_peashooter", new[] { "idle2", "idle3", "plantfood", "water" } },
            // Snap Pea: no idle fidgets, no Plant Food heads, no tube pose.
            { "snappea", new[] { "idle2", "idle3", "head_fire_pf_start", "head_fire_pf_loop", "head_fire_pf_end", "water" } },
            // Infi-nut: the second idle fidget and the tube pose (the export has no Plant Food clip).
            { "infinut", new[] { "idle2", "water" } },
            // Guacodile: no idle fidgets, no Plant Food, no tube pose; "special2_projectile" is the chomp effect prefab's clip (from the same frames).
            { "guacodile", new[] { "idle2", "idle3", "plantfood", "special2_projectile", "water" } },
            // Hurrikale: no idle fidget (the export has no Plant Food clip and no tube pose). Wasabi Whip: no fidgets, no Plant
            // Food, no tube pose. Grimrose: no fidget, no Plant Food, no "rearm" (its re-arming after Plant Food), no tube pose.
            { "hurrikale", new[] { "idle2" } },
            { "wasabiwhip", new[] { "idle2", "idle3", "plantfood_on", "plantfood", "plantfood_off", "water" } },
            { "grimrose", new[] { "idle2", "plantfood_start", "plantfood_loop", "plantfood_end", "rearm", "water" } },
            { "laserbean", new[] { "idle2", "plantfood_on", "plantfood", "plantfood_off", "water" } },
            // Ultomato: only the first idle of each stage (the second ones are rare variants), no Plant Food, no tube pose.
            { "ultomato", new[] { "idle1_2", "idle2_2", "idle3_2", "idle3_3", "plantfood", "water" } },
            // 2026-12-04 round: only what the mod can play (no Plant Food, no tube pose, no idle fidgets).
            { "chilibean", new[] { "idle2", "idle3", "plantfood", "plantfood2", "plantfood3", "plantfood4", "water" } },
            { "homingthistle", new[] { "idle2", "plantfood", "plantfood_loop", "plantfood_end", "water" } },
            { "slingpea", new[] { "idle2", "idle3", "plantfood", "water" } },
            { "hammeruit", new[] { "idle2", "plantfood", "water" } },
            // 2026-12-04 round 6: only what the mod can play (no Plant Food, no tube pose, no idle fidgets, no Reinforce-mint "shield" look).
            { "sunbean", new[] { "idle2", "plantfood_on", "plantfood", "water" } },
            { "blockoli", new[] { "idle2", "idle_with_shield", "attack_shield_start", "attack_shield_loop", "attack_shield_end", "plantfood_start", "plantfood_loop", "plantfood_shield_start", "plantfood_shield_loop", "plantfood_shield_end", "water" } },
            { "applemortar", new[] { "idle2", "idle3", "plantfood", "water" } },
            { "lavaguava", new[] { "idle2", "plantfood_on", "plantfood", "plantfood_off", "water" } },
            { "dartichoke", new[] { "idle2", "idle3", "idle4", "plantfood", "plantfood_loop", "plantfood_end", "water" } },
            // 2026-12-04 round 7: only what the mod can play (no Plant Food, no tube pose, no idle fidgets). Hot Date keeps idle2: it is the
            // "fresh" pose the controller goes back to after a heal (it never plays "idle" from code). Kiwi Beast: only the first idle of each stage.
            { "puffball", new[] { "idle2", "water" } },
            { "boomberry", new[] { "idle2", "plantfood", "water" } },
            { "hotdate", new[] { "plantfood_on", "plantfood", "plantfood_off", "water" } },
            { "kiwibeast", new[] { "idle_stage1_2", "idle_stage1_3", "idle_stage2_2", "idle_stage2_3", "idle_stage3_2", "idle_stage3_3", "plantfood_stage3", "water" } },
            { "ghostpepper", new[] { "idle2", "idle2_fade1", "idle2_fade2", "plantfood_start", "plantfood_loop", "plantfood_end", "plantfood_start_fade1", "plantfood_start_fade2", "water" } },
            // 2026-12-06 round (the next 15 plants): only what the mod can play (no Plant Food, no tube pose, no idle fidgets).
            { "hocus_crocus", new[] { "idle2", "idle3", "plantfood_start", "plantfood_loop", "plantfood_end", "water" } },
            { "headbutter_lettuce", new[] { "idle2", "idle3", "plantfood_on", "plantfood_loop", "plantfood_off", "water" } },
            { "electricblueberry", new[] { "idle1_2", "idle2_1", "idle2_2", "idle2_3", "idle2_4", "idle3_1", "idle3_2", "idle3_3", "idle4_1", "idle4_2", "idle4_3", "plantfood", "water" } },
            { "devourbloom", new[] { "idle2", "plantfood_on", "plantfood_off", "plantfood_replicate_attack", "water" } },
            { "boingsetta", new[] { "idle2", "restore", "idle3", "idle4", "water" } },
            { "vamporcini", new[] { "full_idle", "pf_start", "pf_loop", "pf_end", "death", "water" } },
            { "sweetheartsnare", new[] { "idle_preview", "idle2", "plantfood_on", "water" } },
            { "citron", new[] { "plantfood", "water" } },
            { "dandelion", new[] { "idle2", "plantfood_on", "plantfood", "plantfood_end", "special_attack_start", "special_attack_idle_loop", "special_attack_spawn_ready", "water" } },
            { "sakura", new[] { "idle2", "plantfood", "special_attack_start", "special_attack_idle_loop", "special_attack_spawn_ready", "water" } },
            { "missile_toe", new[] { "idle2", "ready_idle", "plantfood", "water" } },
            { "coconutcannon", new[] { "idle2", "idle3", "plantfood", "water" } },
            { "bowlingbulb", new[] { "plantfood_on", "plantfood_idle", "plantfood1", "plantfood2", "plantfood3", "water" } },
            { "lightningreed", new[] { "idle2", "idle3", "idle4", "plantfood", "water" } },
            { "buttercup", new[] { "idle2", "plantfood", "water" } },
        };

        // Plants whose PAM sounds are NOT baked into their clips (BakeSoundEventsForPlant leaves them out).
        // Sweet Potato: its "Damage_0N" grunts sit on frame 0 of the looping idle_damage* clips, so they would repeat on
        // every loop; a wall has nothing worth playing.
        static readonly HashSet<string> NoBakedSounds = new HashSet<string> { "sweetpotato" };

        // Clips whose PAM sounds are left out while the rest of the plant's clips are baked as usual (plant -> clip labels). Hot Date: the
        // looping idle / damage-tier poses carry a voice line on frame 1 that would repeat on every loop; "death" keeps its launch event.
        static readonly Dictionary<string, string[]> SkippedSoundClips = new Dictionary<string, string[]>
        {
            { "hotdate", new[] { "idle", "idle2", "damage", "damage2", "damage3" } },
        };

        static readonly HashSet<string> NoProjectileImport = new HashSet<string> { "iceweed" };

        // Frame-driven sounds that were placed BY HAND on clips the PAM does not describe (BakeSoundEventsForPlant
        // only covers plant clips). ImportPlantFull regenerates the clips, so they are re-applied here:
        // plant -> (clip path under models/default, frame index in the clip, wem id of the ogg in the plant's sounds/).
        // Frame indexes, not times, so they stay on the same keyframe whatever the clip's sample rate is.
        // Tumbleweed's rolling-ball whooshes (7 events over the 29-frame "animation3" loop, hand-placed 2026-09,
        // read back from the shipped 12 fps clip); the PAM has no events for this projectile at all.
        static readonly Dictionary<string, (string clip, int frame, int wem)[]> HandBakedSounds =
            new Dictionary<string, (string, int, int)[]>
            {
                // Volt Snapdragon: the PAM's Attack_Start sound plays on frame 0; its bank also holds a roar (261756302)
                // that no PAM frame asks for. It goes on the mouth-open frame (use_action, +15). Chosen by ear.
                // Both are listed because this step replaces every PlaySound on the clip.
                { "voltsnapdragon", new[]
                    {
                        ("plant/attack_start/attack_start.anim", 0, 30627921),
                        ("plant/attack_start/attack_start.anim", 15, 261756302),
                    } },
                { "tumbleweed", new[]
                    {
                        ("projectile/animation3/animation3.anim", 1, 961886938),
                        ("projectile/animation3/animation3.anim", 8, 983543462),
                        ("projectile/animation3/animation3.anim", 12, 961886938),
                        ("projectile/animation3/animation3.anim", 19, 961886938),
                        ("projectile/animation3/animation3.anim", 19, 983543462),
                        ("projectile/animation3/animation3.anim", 22, 961886938),
                        ("projectile/animation3/animation3.anim", 26, 983543462),
                        // The lit ball's loop (animation4, 29 frames like animation3) rolls with the same whooshes.
                        ("projectile/animation4/animation4.anim", 1, 961886938),
                        ("projectile/animation4/animation4.anim", 8, 983543462),
                        ("projectile/animation4/animation4.anim", 12, 961886938),
                        ("projectile/animation4/animation4.anim", 19, 961886938),
                        ("projectile/animation4/animation4.anim", 19, 983543462),
                        ("projectile/animation4/animation4.anim", 22, 961886938),
                        ("projectile/animation4/animation4.anim", 26, 983543462),
                    } },
                // Snapdragon: the PAM has no PlaySample on the normal attack, but the Wwise bank has the event for it
                // (id 952945927, 3 variants 168056390/320177576/698354664, name not found in any data file); the
                // first variant on the breath frame (use_action, +19).
                { "snapdragon", new[] { ("plant/attack/attack.anim", 19, 168056390) } },
                // Cold Snapdragon: same situation - the PAM's Play_Plant_ColdSnapDragon_Attack resolves to nothing, and its
                // bank holds the same three breath variants Snapdragon's event 952945927 uses (168056390 / 320177576 /
                // 698354664, ~2.1 s each). The second variant on the breath frame (use_action, +11): a GUESS, not data.
                { "cold_snapdragon", new[] { ("plant/attack/attack.anim", 11, 320177576) } },
                // Guacodile: the chewing croc's loop (effects/chomp, 12 frames) carries the PAM's JawSnap_End at +4
                // (Play_Plant_Guacodile_JawSnap_End, wem 782585501); the effect is not a plant clip, so the baker
                // does not reach it. JawSnap_Start (+2, +8) resolves to nothing.
                { "guacodile", new[] { ("effects/chomp/special2_projectile/special2_projectile.anim", 4, 782585501) } },
                // Laser Bean's PAM has no PlaySample: its shot sound belongs to the data's projectile action. The 0.7 s wem
                // of its two is the shot (the 3 s one is plant food); it goes on the beam's use_action frame (+5).
                { "laserbean", new[] { ("plant/attack/attack.anim", 5, 627329300) } },
                // Spring Bean: the PAM has no sound commands at all; its bank has three events with one sound each
                // (ids 491487756 -> 860752607 3.6 s, 3154183810 -> 940351724 0.84 s, 3525874005 -> 633182573 1.1 s).
                // ASSIGNED BY LENGTH, NOT BY EAR: the short squish on the wind-up (attack), the boing on the spring
                // (attack2). The 3.6 s one is left out.
                { "springbean", new[]
                    {
                        ("plant/attack/attack.anim", 1, 940351724),
                        ("plant/attack2/attack2.anim", 9, 633182573),
                    } },
            };

        static void ApplyHandBakedSounds(string plantName)
        {
            if (!HandBakedSounds.TryGetValue(plantName, out var entries)) return;
            string modelsRoot = $"Assets/plantrip/{plantName}/models/default";
            foreach (var group in entries.GroupBy(e => e.clip))
            {
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{modelsRoot}/{group.Key}");
                if (clip == null)
                {
                    Debug.LogError($"[BakeSound] hand-baked sounds: no clip {modelsRoot}/{group.Key}");
                    continue;
                }
                var times = FrameTimes(clip);
                var events = AnimationUtility.GetAnimationEvents(clip)
                    .Where(ev => ev.functionName != "PlaySound").ToList();
                var added = new List<string>();
                foreach (var (_, frame, wem) in group)
                {
                    var sfx = LoadPlantSound(plantName, wem);
                    if (sfx == null || frame >= times.Length) { Debug.LogError($"[BakeSound] hand-baked {wem}@{frame} unusable in {group.Key}"); continue; }
                    events.Add(new AnimationEvent { time = times[frame], functionName = "PlaySound", objectReferenceParameter = sfx });
                    added.Add($"{wem}@{frame}");
                }
                AnimationUtility.SetAnimationEvents(clip, events.ToArray());
                EditorUtility.SetDirty(clip);
                Debug.Log($"[BakeSound] {plantName}/{group.Key}: hand-baked sounds re-applied [{string.Join(", ", added)}]");
            }
            AssetDatabase.SaveAssets();
        }

        [Serializable] class SndManifest { public SndAnimation[] animations; }

        const string ExportRoot = "D:/PvZ2RipTest/export_all";

        static SndManifest LoadSoundManifest(string exportName, string sub)
        {
            string path = sub == "plant"
                ? $"{ExportRoot}/{exportName}/sounds_manifest.json"
                : $"{ExportRoot}/{exportName}/{sub}/sounds_manifest.json";
            return File.Exists(path) ? JsonUtility.FromJson<SndManifest>(File.ReadAllText(path)) : null;
        }

        // Set by BakeSoundEventsForPlant: the export_all folder name of the plant being baked.
        static string bakeExportName;

        static AudioClip LoadPlantSound(string plantName, int wem)
        {
            string path = $"Assets/plantrip/{plantName}/sounds/{wem}.ogg";
            var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(path);
            if (clip == null)
            {
                // Shared-bank sounds (AUDIO_ALWAYS_LOADED etc.) are ripped into the export's
                // sounds/ folder by plant_sounds.py but were never part of the original import.
                string src = $"{ExportRoot}/{bakeExportName}/sounds/{wem}.ogg";
                if (File.Exists(src))
                {
                    Directory.CreateDirectory($"Assets/plantrip/{plantName}/sounds");
                    File.Copy(src, path, true);
                    AssetDatabase.ImportAsset(path);
                    string bundle = AssetImporter.GetAtPath($"Assets/plantrip/{plantName}/models/default/plant/{plantName}.prefab")?.assetBundleName;
                    if (!string.IsNullOrEmpty(bundle))
                    {
                        AssetImporter.GetAtPath(path)?.SetAssetBundleNameAndVariant(bundle, "");
                    }
                    clip = AssetDatabase.LoadAssetAtPath<AudioClip>(path);
                    Debug.Log($"[BakeSound] pulled {wem}.ogg into {plantName}/sounds (bundle '{bundle}')");
                }
            }
            if (clip == null)
            {
                Debug.LogWarning($"[BakeSound] missing {path} (re-run rip_plant.py / plant_sounds.py for this plant)");
            }
            return clip;
        }

        static float[] FrameTimes(AnimationClip clip)
        {
            var binding = EditorCurveBinding.PPtrCurve("", typeof(SpriteRenderer), "m_Sprite");
            var keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
            return keys == null ? new float[0] : keys.Select(k => k.time).ToArray();
        }

        // Replaces a clip's PlaySound/PlaySoundEvent events with one PlaySound per (event, layer).
        // `events` is (frame offset, sound pick) pairs. Returns a one-line summary.
        // `launchFrame` >= 0 also (re)places the clip's single ExecuteAttack event at that frame offset.
        static string ReplaceSoundEvents(string plantName, string clipPath, List<(int frame, int pick)> events,
            List<int> launchFrames = null, bool ownerDieAtEnd = false)
        {
            bool replaceLaunch = launchFrames != null;
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
            if (clip == null) return null;

            var times = FrameTimes(clip);
            var kept = new List<AnimationEvent>();
            var removed = new List<string>();
            foreach (var ev in AnimationUtility.GetAnimationEvents(clip))
            {
                if (ev.functionName == "PlaySound" || ev.functionName == "PlaySoundEvent")
                {
                    removed.Add($"{(ev.objectReferenceParameter != null ? ev.objectReferenceParameter.name : ev.stringParameter)}@{ev.time:0.###}");
                }
                else if (replaceLaunch && ev.functionName == "ExecuteAttack")
                {
                    removed.Add($"ExecuteAttack@{ev.time:0.###}");
                }
                else if (ownerDieAtEnd && ev.functionName == "OwnerDie")
                {
                    removed.Add($"OwnerDie@{ev.time:0.###}");
                }
                else
                {
                    kept.Add(ev);
                }
            }

            var added = new List<string>();
            foreach (var (frame, pick) in events)
            {
                var sfx = LoadPlantSound(plantName, pick);
                if (sfx == null || times.Length == 0) continue;
                float t = times[Math.Min(frame, times.Length - 1)];
                if (frame >= times.Length)
                {
                    Debug.LogWarning($"[BakeSound] {clipPath}: event frame {frame} is past the clip's {times.Length} keyframes - clamped to the last frame.");
                }
                kept.Add(new AnimationEvent { time = t, functionName = "PlaySound", objectReferenceParameter = sfx });
                added.Add($"{pick}@{t:0.###}");
            }

            if (replaceLaunch && times.Length > 0)
            {
                foreach (int launchFrame in launchFrames)
                {
                    float t = times[Math.Min(launchFrame, times.Length - 1)];
                    kept.Add(new AnimationEvent { time = t, functionName = "ExecuteAttack" });
                    added.Add($"ExecuteAttack@{t:0.###}");
                }
            }

            if (ownerDieAtEnd && times.Length > 1)
            {
                // Second-to-last keyframe: an event exactly at the clip's end can be skipped.
                float t = times[times.Length - 2];
                kept.Add(new AnimationEvent { time = t, functionName = "OwnerDie" });
                added.Add($"OwnerDie@{t:0.###}");
            }

            AnimationUtility.SetAnimationEvents(clip, kept.ToArray());
            EditorUtility.SetDirty(clip);
            return $"removed [{string.Join(", ", removed)}] added [{string.Join(", ", added)}]";
        }

        // Bakes a plant's own animations only. Projectile HIT sounds are deliberately NOT baked: in this
        // mod they are code-driven (CustomProjectileDefinition.SetHitSfx, like Tumbleweed/Bloomerang),
        // so an Animation Event there would play the sound twice. plant_sounds.py prints the SetHitSfx
        // line for each plant instead.
        public static void BakeSoundEventsForPlant(string plantName, string exportName)
        {
            bakeExportName = exportName;
            if (NoBakedSounds.Contains(plantName))
            {
                Debug.Log($"[BakeSound] {plantName}: listed in NoBakedSounds - skipped.");
                return;
            }
            string modelsRoot = $"Assets/plantrip/{plantName}/models/default";
            var manifest = LoadSoundManifest(exportName, "plant");
            if (manifest == null || manifest.animations == null)
            {
                Debug.Log($"[BakeSound] {plantName}: no sounds_manifest.json - skipped.");
                return;
            }

            AssetDatabase.Refresh();
            int clipsTouched = 0;
            foreach (var anim in manifest.animations)
            {
                string clipPath = $"{modelsRoot}/plant/{anim.label}/{anim.label}.anim";
                var wanted = new List<(int, int)>();
                foreach (var e in anim.events ?? new SndEvent[0])
                    foreach (var l in e.layers ?? new SndLayer[0])
                        wanted.Add((e.frame, l.pick));
                if (SkippedSoundClips.TryGetValue(plantName, out var skippedClips) && Array.IndexOf(skippedClips, anim.label) >= 0)
                    wanted.Clear();

                List<int> launchFrames = null;
                if (LaunchEventPlants.TryGetValue(plantName, out var launchClip) && launchClip(anim.label))
                {
                    launchFrames = new List<int>();
                    // use_action, or use_action1..N (Peapod: one marker per head - its single-head "attack"
                    // clip only has use_action1), or use_special (sun plants), or the plant's own extra command.
                    foreach (var a in anim.actions ?? new SndAction[0])
                    {
                        if (ExclusiveLaunchCommands.TryGetValue(plantName, out var onlyCommands))
                        {
                            if (Array.IndexOf(onlyCommands, a.command) >= 0) launchFrames.Add(a.frame);
                            continue;
                        }
                        ExtraLaunchCommands.TryGetValue(plantName, out var extraCommand);
                        if (a.command.StartsWith("use_action") || a.command == "use_special"
                            || (extraCommand != null && a.command == extraCommand)) launchFrames.Add(a.frame);
                    }
                    if (ExtraLaunchSamples.TryGetValue(plantName, out var sampleName))
                    {
                        foreach (var e in anim.events ?? new SndEvent[0])
                            if (e.sample != null && e.sample.Contains(sampleName)) launchFrames.Add(e.frame);
                    }
                    if (ExtraLaunchFrames.TryGetValue(plantName, out var fixedFrames) && fixedFrames.TryGetValue(anim.label, out var fixedFrame))
                    {
                        launchFrames.Add(fixedFrame);
                    }
                    if (launchFrames.Count > 0 && ExtraLaunchOffsets.TryGetValue(plantName, out var offsets))
                    {
                        int first = launchFrames.Min();
                        launchFrames = offsets.Select(o => first + o).Distinct().ToList();
                    }
                    if (launchFrames.Count == 0)
                        Debug.LogWarning($"[BakeSound] {plantName}/{anim.label}: opted in to ExecuteAttack but the PAM has no use_action/use_special marker.");
                }

                bool ownerDie = OwnerDieClips.TryGetValue(plantName, out var dieLabel) && dieLabel.Split(',').Any(pattern => MatchesClipLabel(pattern, anim.label));

                var summary = ReplaceSoundEvents(plantName, clipPath, wanted, launchFrames, ownerDie);
                if (summary == null)
                {
                    if (wanted.Count > 0)
                        Debug.Log($"[BakeSound] {plantName}/{anim.label}: no such clip in the project ({wanted.Count} sound(s) not baked).");
                    continue;
                }
                clipsTouched++;
                Debug.Log($"[BakeSound] {plantName}/{anim.label}: {summary}");
            }

            AssetDatabase.SaveAssets();
            Debug.Log($"[BakeSound] {plantName}: {clipsTouched} clip(s) updated.");
        }

        // Batch entry point: re-bake sounds onto ALREADY-imported plants (never re-imports, so
        // hand-tuned controllers survive) and rebuild every tagged bundle with the plants' existing
        // bundle names. Reads D:/PvZ2RipTest/bake_sounds.txt: one plant per line, lowercase project
        // folder name.
        public static void BakeSoundEventsListed()
        {
            const string listFile = "D:/PvZ2RipTest/bake_sounds.txt";
            const string outputDir = "D:/PvZ2RipTest/bundles";
            if (!File.Exists(listFile))
            {
                Debug.LogError($"[BakeSound] {listFile} not found.");
                EditorApplication.Exit(1);
                return;
            }

            foreach (var raw in File.ReadAllLines(listFile))
            {
                var parts = raw.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;
                BakeSoundEventsForPlant(parts[0].ToLowerInvariant(), parts[0].ToUpperInvariant());
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Directory.CreateDirectory(outputDir);
            var built = BuildPipeline.BuildAssetBundles(outputDir, BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);
            if (built == null)
            {
                Debug.LogError("[BakeSound] BuildAssetBundles failed - manifest is null.");
                EditorApplication.Exit(1);
                return;
            }
            Debug.Log($"[BakeSound] Rebuilt {built.GetAllAssetBundles().Length} bundle(s) -> {outputDir}");
            EditorApplication.Exit(0);
        }

        static void TagPlantBundle(string bundleName, string plantName, bool hasProjectile, bool hasImpact,
            bool hasSeedPacket, IEnumerable<string> effectNames = null)
        {
            string modelsRoot = $"Assets/plantrip/{plantName}/models/default";
            TagForBundle(bundleName, $"{modelsRoot}/plant/{plantName}.prefab", $"Assets/plantrip/{plantName}/sounds");

            if (hasProjectile)
            {
                TagAsset(bundleName, $"{modelsRoot}/projectile/projectile.prefab");
            }
            if (hasImpact)
            {
                TagAsset(bundleName, $"{modelsRoot}/projectile_hit/projectile_hit.prefab");
            }
            if (hasSeedPacket)
            {
                TagAsset(bundleName, $"Assets/plantrip/{plantName}/SPR_SeedPacket_{plantName}.png");
            }
            // Effect prefabs (PvZRipImporter.ImportPlantEffects): models/default/effects/<name>/<name>.prefab.
            if (effectNames != null)
            {
                foreach (var effect in effectNames)
                {
                    TagAsset(bundleName, $"{modelsRoot}/effects/{effect}/{effect}.prefab");
                }
            }
        }

        static void TagAsset(string bundleName, string assetPath)
        {
            var importer = AssetImporter.GetAtPath(assetPath);
            importer?.SetAssetBundleNameAndVariant(bundleName, "");
        }

        static void TagForBundle(string bundleName, string assetPath, string soundsDir)
        {
            var importer = AssetImporter.GetAtPath(assetPath);
            if (importer == null)
            {
                throw new FileNotFoundException($"no asset found at '{assetPath}'");
            }
            importer.SetAssetBundleNameAndVariant(bundleName, "");

            if (!string.IsNullOrEmpty(soundsDir) && Directory.Exists(soundsDir))
            {
                foreach (var ogg in Directory.GetFiles(soundsDir, "*.ogg"))
                {
                    var soundImporter = AssetImporter.GetAtPath(ogg);
                    soundImporter?.SetAssetBundleNameAndVariant(bundleName, "");
                }
            }
        }

        public static void BuildBundle(string bundleName, string assetPath, string soundsDir, string outputDir)
        {
            var importer = AssetImporter.GetAtPath(assetPath);
            if (importer == null)
            {
                Debug.LogError($"[PvZBundleBuilder] No asset found at '{assetPath}'");
                EditorApplication.Exit(1);
                return;
            }
            importer.SetAssetBundleNameAndVariant(bundleName, "");

            if (!string.IsNullOrEmpty(soundsDir) && Directory.Exists(soundsDir))
            {
                foreach (var ogg in Directory.GetFiles(soundsDir, "*.ogg"))
                {
                    var soundImporter = AssetImporter.GetAtPath(ogg);
                    if (soundImporter != null)
                    {
                        soundImporter.SetAssetBundleNameAndVariant(bundleName, "");
                    }
                }
            }
            AssetDatabase.Refresh();

            var membersNow = AssetDatabase.GetAssetPathsFromAssetBundle(bundleName);
            Debug.Log($"[PvZBundleBuilder] '{bundleName}' members per AssetDatabase: {string.Join(", ", membersNow)}");

            Directory.CreateDirectory(outputDir);

            var manifest = BuildPipeline.BuildAssetBundles(
                outputDir,
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);

            if (manifest == null)
            {
                Debug.LogError("[PvZBundleBuilder] BuildAssetBundles failed - manifest is null.");
                EditorApplication.Exit(1);
                return;
            }

            Debug.Log($"[PvZBundleBuilder] Built bundle '{bundleName}' -> {outputDir}/{bundleName}");
        }
    }
}
