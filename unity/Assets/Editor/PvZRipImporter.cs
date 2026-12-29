using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace PvZRip.Editor
{
    /// <summary>
    /// Imports a plant exported by the PAM compositor (frames dir with per-label
    /// subfolders + manifest.tsv, plus a sounds dir of .ogg files) and builds the
    /// sprite/AnimationClip/AnimatorController/prefab set, matching the convention
    /// already used by pvzegyptianbundle/pvzmintbundle's shipped plants: frames live
    /// directly alongside their .anim clip under models/default/&lt;object&gt;/&lt;label&gt;/.
    /// </summary>
    public static class PvZRipImporter
    {
        // Convenience entry point for -batchmode -executeMethod invocation.
        public static void ImportBonkChoyTest()
        {
            ImportPlant(
                "bonkchoy_repro",
                "D:/PvZ2RipTest/export_bonkchoy",
                "D:/PvZ2RipTest/ww2ogg",
                12f);
            EditorApplication.Exit(0);
        }

        // Plant-only import (legacy entry point, still used by the bundle builder for
        // plants that only export a base "frames" dir).
        public static void ImportPlant(string plantName, string framesDir, string soundsDir, float sampleRate)
        {
            string destRoot = $"Assets/plantrip/{plantName}/models/default/plant";
            BuildAnimatedObject(destRoot, plantName, framesDir, sampleRate,
                out int frameCount, out int stateCount);

            int soundCount = ImportSounds(plantName, soundsDir);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log($"[PvZRipImporter] Imported '{plantName}': {stateCount} states, {frameCount} frames, " +
                      $"{soundCount} sounds -> {destRoot}/{plantName}.prefab");
        }

        // Full import: base plant + optional projectile / projectile_hit sub-objects +
        // optional seed packet sprite, matching the real shipped folder layout
        // (Assets/plant/<name>/models/default/{plant,projectile,projectile_hit}/...).
        public static void ImportPlantFull(string plantName, string plantFramesDir, string soundsDir,
            string projectileFramesDir, string projectileHitFramesDir, string seedPacketPng, float sampleRate,
            ICollection<string> excludePlantLabels = null)
        {
            string root = $"Assets/plantrip/{plantName}/models/default";
            // excludePlantLabels: clip labels of the PLANT object that are left out of the import (no sprites,
            // clip or state), for art the mod can never reach (see PvZBundleBuilder.ExcludedPlantLabels).
            BuildAnimatedObject($"{root}/plant", plantName, plantFramesDir, sampleRate,
                out int frameCount, out int stateCount, excludePlantLabels);

            int soundCount = ImportSounds(plantName, soundsDir);

            bool hasProjectile = !string.IsNullOrEmpty(projectileFramesDir) && Directory.Exists(projectileFramesDir);
            if (hasProjectile)
            {
                // Aimed shots (Homing Thistle, Sling Pea) are rotated and placed by code on the line to their target: their
                // sprites are centred on the projectile's own position instead of sitting above a far-below anchor.
                BuildAnimatedObject($"{root}/projectile", "projectile", projectileFramesDir, sampleRate,
                    out _, out _, null, CenteredProjectilePivot.Contains(plantName));
            }

            bool hasImpact = !string.IsNullOrEmpty(projectileHitFramesDir) && Directory.Exists(projectileHitFramesDir);
            if (hasImpact)
            {
                BuildAnimatedObject($"{root}/projectile_hit", "projectile_hit", projectileHitFramesDir, sampleRate,
                    out _, out _);
            }

            bool hasSeedPacket = !string.IsNullOrEmpty(seedPacketPng) && File.Exists(seedPacketPng);
            if (hasSeedPacket)
            {
                ImportSeedPacket(plantName, seedPacketPng);
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log($"[PvZRipImporter] Imported '{plantName}': {stateCount} states, {frameCount} frames, " +
                      $"{soundCount} sounds, projectile={hasProjectile}, hit={hasImpact}, seedpacket={hasSeedPacket}");
        }

        // Plants (lower-case names) whose PROJECTILE sprites get a centred pivot (see ImportPlantFull).
        public static readonly HashSet<string> CenteredProjectilePivot = new HashSet<string> { "homingthistle", "slingpea", "applemortar", "dartichoke", "boomberry" };

        // Effects (plant/effect) that fly like a projectile and are placed/rotated by code: centred pivot like the projectiles above
        // (Dartichoke's critical leaf is spawned as a custom projectile whose skin is this effect's prefab).
        public static readonly HashSet<string> CenteredEffects = new HashSet<string> { "dartichoke/crit" };

        [System.Serializable]
        class EffectSettings { public int hold_frames; public int fade_frames; public float frame_rate; }

        // Extra animated effects a plant spawns on its own (rip_plant.py "effects"): every folder under
        // <plantDir>/effects/<name>/ (frames/ + effect.json) becomes its own prefab + AnimatorController under
        // Assets/plantrip/<plant>/models/default/effects/<name>/<name>.prefab - same layout and 30 fps clips as the
        // plant's other sub-objects, tagged into the plant's bundle by PvZBundleBuilder.TagPlantBundle. The
        // effect's default state plays on its own when the prefab is instantiated (no code timers); it is a
        // play-once clip. effect.json's hold_frames / fade_frames extend that clip (see ExtendEffectClip).
        // Returns the effect names that were imported.
        public static List<string> ImportPlantEffects(string plantName, string plantExportDir, float sampleRate)
        {
            var imported = new List<string>();
            string effectsRoot = Path.Combine(plantExportDir, "effects");
            if (!Directory.Exists(effectsRoot)) return imported;

            foreach (var effectDir in Directory.GetDirectories(effectsRoot).OrderBy(d => d))
            {
                string effectName = Path.GetFileName(effectDir);
                string framesDir = Path.Combine(effectDir, "frames");
                if (!File.Exists(Path.Combine(framesDir, "manifest.tsv"))) continue;

                var settings = new EffectSettings();
                string settingsPath = Path.Combine(effectDir, "effect.json");
                if (File.Exists(settingsPath)) settings = JsonUtility.FromJson<EffectSettings>(File.ReadAllText(settingsPath));
                // The effect PAM's own frame rate when the rip recorded one (some PvZ2 effects are 24 fps, most
                // are 30), else the plant's.
                float effectRate = settings.frame_rate > 0f ? settings.frame_rate : sampleRate;

                string objectRoot = $"Assets/plantrip/{plantName}/models/default/effects/{effectName}";
                BuildAnimatedObject(objectRoot, effectName, framesDir, effectRate, out int frames, out int states, null,
                    CenteredEffects.Contains($"{plantName}/{effectName}"));
                if (settings.hold_frames > 0 || settings.fade_frames > 0)
                {
                    foreach (var clipPath in AssetDatabase.FindAssets("t:AnimationClip", new[] { objectRoot }))
                    {
                        ExtendEffectClip(AssetDatabase.GUIDToAssetPath(clipPath), effectRate, settings.hold_frames, settings.fade_frames);
                    }
                }
                AssetDatabase.SaveAssets();
                AssetDatabase.Refresh();
                Debug.Log($"[PvZRipImporter] Imported effect '{plantName}/{effectName}': {states} clip(s), {frames} frames, " +
                          $"hold {settings.hold_frames} + fade {settings.fade_frames} frames -> {objectRoot}/{effectName}.prefab");
                imported.Add(effectName);
            }
            return imported;
        }

        // The PAM of a one-shot ground effect just stops on its last frame - how long the effect then stays is the
        // game's decision (PvZ2's data does not say). The clip is extended frame-driven instead of by a code timer:
        // its last sprite is held for holdFrames, then the SpriteRenderer alpha fades 1 -> 0 over fadeFrames.
        // After the clip's last key the Animator keeps the final (invisible) pose until the instance is destroyed.
        static void ExtendEffectClip(string clipPath, float sampleRate, int holdFrames, int fadeFrames)
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
            if (clip == null) return;

            var spriteBinding = EditorCurveBinding.PPtrCurve("", typeof(SpriteRenderer), "m_Sprite");
            var keys = AnimationUtility.GetObjectReferenceCurve(clip, spriteBinding);
            if (keys == null || keys.Length == 0) return;

            float lastSpriteTime = keys[keys.Length - 1].time;
            float holdEnd = lastSpriteTime + holdFrames / sampleRate;
            float end = holdEnd + fadeFrames / sampleRate;

            if (end > lastSpriteTime)
            {
                // Same sprite again at the end so the clip is as long as hold + fade.
                var extended = new List<ObjectReferenceKeyframe>(keys)
                {
                    new ObjectReferenceKeyframe { time = end, value = keys[keys.Length - 1].value }
                };
                AnimationUtility.SetObjectReferenceCurve(clip, spriteBinding, extended.ToArray());
            }

            if (fadeFrames > 0)
            {
                var alpha = new AnimationCurve(
                    new Keyframe(0f, 1f),
                    new Keyframe(holdEnd, 1f),
                    new Keyframe(end, 0f));
                for (int i = 0; i < alpha.length; i++)
                {
                    AnimationUtility.SetKeyLeftTangentMode(alpha, i, AnimationUtility.TangentMode.Linear);
                    AnimationUtility.SetKeyRightTangentMode(alpha, i, AnimationUtility.TangentMode.Linear);
                }
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(SpriteRenderer), "m_Color.a"), alpha);
            }

            EditorUtility.SetDirty(clip);
            AssetDatabase.SaveAssets();
            Debug.Log($"[PvZRipImporter] Extended effect clip {clipPath}: last sprite {lastSpriteTime:F3}s, hold to {holdEnd:F3}s, " +
                      $"fade to {end:F3}s (alpha curve: {(fadeFrames > 0)})");
        }

        static int ImportSounds(string plantName, string soundsDir)
        {
            if (string.IsNullOrEmpty(soundsDir) || !Directory.Exists(soundsDir))
            {
                return 0;
            }
            string soundsDest = $"Assets/plantrip/{plantName}/sounds";
            Directory.CreateDirectory(soundsDest);
            foreach (var ogg in Directory.GetFiles(soundsDir, "*.ogg"))
            {
                File.Copy(ogg, $"{soundsDest}/{Path.GetFileName(ogg)}", true);
            }
            AssetDatabase.Refresh();
            return Directory.GetFiles(soundsDir, "*.ogg").Length;
        }

        static void ImportSeedPacket(string plantName, string seedPacketPng)
        {
            string dest = $"Assets/plantrip/{plantName}/SPR_SeedPacket_{plantName}.png";
            File.Copy(seedPacketPng, dest, true);
            AssetDatabase.Refresh();
            var importer = (TextureImporter)AssetImporter.GetAtPath(dest);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.alphaIsTransparency = true;
            importer.SaveAndReimport();
        }

        // Bulk-export default for which labels are ambient/ongoing (loop) vs a
        // one-shot action that should play once and return to idle. Deliberately
        // simple - wrong for plants with multi-stage growth, reload sequences, or
        // multiple idle variants (e.g. a shield-break landing in an unshielded
        // idle instead of the default one), which get their transitions hand-fixed
        // in Unity's Animator window when that specific plant is implemented.
        static bool IsLoopingLabel(string label)
        {
            string l = label.ToLowerInvariant();
            return l.Contains("idle") || l.Contains("water") || l.Contains("loop");
        }

        // ---- GPU texture compression (opt-in) --------------------------------------------------------------
        // Unity only GPU-compresses a texture whose width AND height are multiples of 4, and the compositor's tight
        // crops come out at sizes like 149x187, so every frame has always shipped as raw RGBA32 (4 bytes a pixel).
        // If D:/PvZ2RipTest/build_texcomp.txt exists, its first line picks a mode and each frame is first padded
        // (transparent pixels added on the top and right, so the bottom-left stays put; the pivot fraction is
        // rescaled so the anchor does not move) up to a multiple of 4:
        //   pad     pad only; Unity's default "Normal Quality" compression then applies (DXT5)
        //   hq      pad + High Quality compression (BC7, the same 1 byte a pixel as DXT5, far fewer block artefacts)
        //   crunch  pad + Normal Quality DXT5 with Crunch (smallest on disk, lossy, slower to load)
        // No file = the old behaviour, byte for byte.
        const string TexCompFile = "D:/PvZ2RipTest/build_texcomp.txt";
        static string texCompMode;

        static string TexCompMode
        {
            get
            {
                if (texCompMode == null)
                {
                    texCompMode = "";
                    if (File.Exists(TexCompFile))
                    {
                        var line = File.ReadAllLines(TexCompFile).Select(l => l.Trim().ToLowerInvariant()).FirstOrDefault(l => l.Length > 0);
                        if (!string.IsNullOrEmpty(line)) texCompMode = line;
                        Debug.Log($"[PvZRipImporter] build_texcomp.txt present - texture mode '{texCompMode}'");
                    }
                }
                return texCompMode;
            }
        }

        static void ApplyTextureCompression(TextureImporter importer)
        {
            string mode = TexCompMode;
            if (mode == "") return;
            importer.mipmapEnabled = false;
            switch (mode)
            {
                case "hq":
                    importer.textureCompression = TextureImporterCompression.CompressedHQ;
                    importer.crunchedCompression = false;
                    break;
                case "crunch":
                    importer.textureCompression = TextureImporterCompression.Compressed;
                    importer.crunchedCompression = true;
                    importer.compressionQuality = 75;
                    break;
                default: // "pad"
                    importer.textureCompression = TextureImporterCompression.Compressed;
                    importer.crunchedCompression = false;
                    break;
            }
        }

        static void CopyFrame(string src, string dst, ref (float px, float py) pivot)
        {
            if (TexCompMode == "")
            {
                File.Copy(src, dst, true);
                return;
            }

            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                tex.LoadImage(File.ReadAllBytes(src));
                int w = tex.width, h = tex.height;
                int pw = (w + 3) & ~3, ph = (h + 3) & ~3;
                if (pw == w && ph == h)
                {
                    File.Copy(src, dst, true);
                    return;
                }

                var padded = new Texture2D(pw, ph, TextureFormat.RGBA32, false);
                padded.SetPixels32(new Color32[pw * ph]);               // all transparent
                padded.SetPixels32(0, 0, w, h, tex.GetPixels32());      // original at the bottom-left
                File.WriteAllBytes(dst, padded.EncodeToPNG());
                Object.DestroyImmediate(padded);
                pivot = (pivot.px * w / pw, pivot.py * h / ph);
            }
            finally
            {
                Object.DestroyImmediate(tex);
            }
        }

        // Renders one animated sub-object (plant / projectile / projectile_hit): reads
        // manifest.tsv, imports each frame as a pivot-aligned Sprite directly under
        // <objectRoot>/<label>/, builds one looping AnimationClip per label, an
        // AnimatorController switching between them, and a prefab with
        // SpriteRenderer + Animator + AudioSource. AnimationScripts is deliberately NOT
        // added here - PvZReCoreLib's SpriteRendererSkin.ApplySkin already does
        // transform.Find("anim").AddComponent<AnimationScripts>() at runtime after
        // instantiation, and baking a second copy into the prefab's serialized YAML
        // doesn't survive the Editor -> AssetBundle -> IL2CPP-player round trip (shows
        // up as "referenced script ... is missing" in the player log) and was breaking
        // the whole GameObject's rendering.
        static void BuildAnimatedObject(string objectRoot, string objectName, string framesDir, float sampleRate,
            out int frameCount, out int stateCount, ICollection<string> excludeLabels = null, bool centerPivot = false)
        {
            Directory.CreateDirectory(objectRoot);
            AssetDatabase.Refresh();

            var frameInfo = new Dictionary<string, (float px, float py)>();
            var labelOrder = new List<string>();
            var labelFrames = new Dictionary<string, List<string>>();

            string manifestPath = Path.Combine(framesDir, "manifest.tsv");
            foreach (var line in File.ReadAllLines(manifestPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split('\t');
                if (parts.Length < 4) continue;
                string label = parts[0], filename = parts[1];
                if (excludeLabels != null && excludeLabels.Contains(label)) continue;
                float px = float.Parse(parts[2], CultureInfo.InvariantCulture);
                float py = float.Parse(parts[3], CultureInfo.InvariantCulture);
                if (centerPivot) { px = 0.5f; py = 0.5f; }
                frameInfo[$"{label}/{filename}"] = (px, py);
                if (!labelFrames.TryGetValue(label, out var list))
                {
                    list = new List<string>();
                    labelFrames[label] = list;
                    labelOrder.Add(label);
                }
                list.Add(filename);
            }

            foreach (var label in labelOrder)
            {
                string labelDir = $"{objectRoot}/{label}";
                Directory.CreateDirectory(labelDir);
                foreach (var filename in labelFrames[label])
                {
                    string src = Path.Combine(framesDir, label, filename);
                    string dst = $"{labelDir}/{filename}";
                    string key = $"{label}/{filename}";
                    var pivot = frameInfo[key];
                    CopyFrame(src, dst, ref pivot);
                    frameInfo[key] = pivot;
                }
            }
            AssetDatabase.Refresh();

            var spriteAssets = new Dictionary<string, Sprite>();
            foreach (var label in labelOrder)
            {
                foreach (var filename in labelFrames[label])
                {
                    string dst = $"{objectRoot}/{label}/{filename}";
                    var importer = (TextureImporter)AssetImporter.GetAtPath(dst);
                    importer.textureType = TextureImporterType.Sprite;
                    importer.spriteImportMode = SpriteImportMode.Single;
                    importer.alphaIsTransparency = true;
                    ApplyTextureCompression(importer);

                    var settings = new TextureImporterSettings();
                    importer.ReadTextureSettings(settings);
                    // Pivot straight from the manifest: x = 0.5 (frames are cropped symmetric around the anchor
                    // x), y = (frame bottom - lowest point of the whole animation set) / frame height, i.e. 0 for
                    // the lowest frame and NEGATIVE (pivot below the image) for higher ones, so every frame
                    // shares ONE fixed bottom-middle anchor. See README "Frame cropping and the anchor" and
                    // pam_compositor.py export_all. No per-plant offset exists in the mod code: it is all baked
                    // in at export time, like real prefabs bake theirs into the "anim" child's transform.
                    settings.spriteAlignment = (int)SpriteAlignment.Custom;
                    var (px, py) = frameInfo[$"{label}/{filename}"];
                    settings.spritePivot = new Vector2(px, py);
                    // Real shipped plants use spritePixelsToUnits: 1 (1 px = 1 Unity
                    // unit), matching the game's pixel-coordinate world space. Leaving
                    // Unity's default of 100 here rendered everything at 1/100th scale
                    // - a few pixels on screen, effectively invisible.
                    settings.spritePixelsPerUnit = 1f;
                    importer.SetTextureSettings(settings);
                    importer.SaveAndReimport();

                    spriteAssets[$"{label}/{filename}"] = AssetDatabase.LoadAssetAtPath<Sprite>(dst);
                }
            }

            var clips = new Dictionary<string, AnimationClip>();
            foreach (var label in labelOrder)
            {
                var clip = new AnimationClip { frameRate = sampleRate };
                var frames = labelFrames[label];
                var keyframes = new ObjectReferenceKeyframe[frames.Count];
                for (int i = 0; i < frames.Count; i++)
                {
                    keyframes[i] = new ObjectReferenceKeyframe
                    {
                        time = i / sampleRate,
                        value = spriteAssets[$"{label}/{frames[i]}"]
                    };
                }
                var binding = EditorCurveBinding.PPtrCurve("", typeof(SpriteRenderer), "m_Sprite");
                AnimationUtility.SetObjectReferenceCurve(clip, binding, keyframes);

                // One-shot action labels (attack, etc.) must NOT loop - real
                // Bloomerang's controller has an idle<->shooting transition pair;
                // ours had no transitions at all, so with every clip set to loop,
                // calling PlayAnimation("attack") just looped the attack clip
                // forever (visibly: mouth stuck open) since nothing ever returned
                // to idle. Ambient/ongoing labels (idle, water, *loop*) still loop
                // normally. This is a bulk-export DEFAULT, not meant to be correct
                // for every plant's specific animation graph (multi-stage growth,
                // shield states, reload sequences, etc.) - those get hand-fixed in
                // Unity's Animator window per-plant when actually implementing that
                // plant's behavior controller; the generated ac.controller is a
                // normal, fully-editable asset like any hand-authored one.
                var clipSettings = AnimationUtility.GetAnimationClipSettings(clip);
                clipSettings.loopTime = IsLoopingLabel(label);
                AnimationUtility.SetAnimationClipSettings(clip, clipSettings);

                string clipPath = $"{objectRoot}/{label}/{label}.anim";
                AssetDatabase.CreateAsset(clip, clipPath);
                clips[label] = clip;
            }
            AssetDatabase.SaveAssets();

            string controllerPath = $"{objectRoot}/ac.controller";
            var controller = AnimatorController.CreateAnimatorControllerAtPath(controllerPath);
            var stateMachine = controller.layers[0].stateMachine;
            AnimatorState defaultState = null;
            var states = new Dictionary<string, AnimatorState>();
            foreach (var label in labelOrder)
            {
                var state = stateMachine.AddState(label);
                state.motion = clips[label];
                state.speed = 1f;
                states[label] = state;
                if (label == "idle" || defaultState == null) defaultState = state;
            }
            stateMachine.defaultState = defaultState;

            // One-shot states (see the loopTime comment above) automatically return
            // to the default/idle state once their clip finishes playing, matching
            // real Bloomerang's idle<->shooting transition pair - no exit-time
            // condition/parameter needed since PlayAnimation() always re-triggers
            // the state directly via Animator.Play(). Bulk-export default only -
            // some plants need a one-shot to land somewhere other than the single
            // default idle (e.g. a shield-break landing in an unshielded idle
            // instead), which means rewiring this specific transition's target in
            // the Animator window when implementing that plant, not changing this
            // generator.
            foreach (var label in labelOrder)
            {
                if (IsLoopingLabel(label) || states[label] == defaultState) continue;
                var toIdle = states[label].AddTransition(defaultState);
                toIdle.hasExitTime = true;
                toIdle.exitTime = 1f;
                toIdle.duration = 0f;
                toIdle.hasFixedDuration = true;
            }

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();

            var root = new GameObject(objectName);
            var animGo = new GameObject("anim");
            animGo.transform.SetParent(root.transform);

            animGo.AddComponent<SpriteRenderer>();
            var audioSrc = animGo.AddComponent<AudioSource>();
            audioSrc.playOnAwake = false;

            var animator = animGo.AddComponent<Animator>();
            animator.runtimeAnimatorController = controller;

            string prefabPath = $"{objectRoot}/{objectName}.prefab";
            PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
            Object.DestroyImmediate(root);

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            frameCount = frameInfo.Count;
            stateCount = labelOrder.Count;
        }
    }
}
