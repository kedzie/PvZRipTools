using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace PvZRip.Editor
{
    // Builds pvzplantfoodbundle: one skin-shaped prefab per Plant Food overlay (root -> "anim" with SpriteRenderer,
    // AudioSource and Animator), from what plantfood_art.py staged in D:/PvZ2RipTest/plantfood_art. The mod draws these
    // over the plant (CoreLib PlantSkinOverlay), so no plant's own bundle is touched.
    //
    // A state either loops, leads into "next" when it has played (exit time), or holds its last frame until the code plays
    // another. Sounds and attack frames are Animation Events (CoreLib AnimationScripts). The first state is the default.
    //
    // Nothing is tagged: the bundle is listed explicitly, so no other bundle and no build_only.txt is involved.
    //   Unity.exe -batchmode -nographics -projectPath ...\unity -executeMethod PvZRip.Editor.PvZPlantFoodBuilder.Build -quit
    public static class PvZPlantFoodBuilder
    {
        const string StagingRoot = "D:/PvZ2RipTest/plantfood_art";
        const string OutputDir = "D:/PvZ2RipTest/bundles_pf";
        const string AssetRoot = "Assets/plantrip/plantfood";
        const string BundleName = "pvzplantfoodbundle";

        [Serializable] class Frame { public string file; public float px; public float py; }
        [Serializable] class Ev { public int frame; public string function; public string sound; }
        [Serializable] class State { public string name; public float fps; public bool loop; public string next; public Frame[] frames; public Ev[] events; }
        [Serializable] class Spec { public string name; public State[] states; }

        public static void Build()
        {
            Directory.CreateDirectory(AssetRoot);
            AssetDatabase.Refresh();

            var prefabs = new List<string>();
            foreach (var staged in Directory.GetDirectories(StagingRoot).OrderBy(d => d))
            {
                if (!File.Exists(Path.Combine(staged, "spec.json"))) continue;   // still being staged
                string json = File.ReadAllText(Path.Combine(staged, "spec.json"));
                var spec = JsonUtility.FromJson<Spec>(json);

                // Unchanged art keeps its imported assets (texture compression is slow).
                string root = $"{AssetRoot}/{spec.name}";
                string stamp = $"{root}/spec.stamp";
                string prefab = $"{root}/{spec.name}.prefab";
                if (File.Exists(stamp) && File.ReadAllText(stamp) == json && File.Exists(prefab))
                {
                    prefabs.Add(prefab);
                    continue;
                }

                if (AssetDatabase.IsValidFolder(root)) AssetDatabase.DeleteAsset(root);
                prefabs.Add(BuildPrefab(spec, staged));
                File.WriteAllText(stamp, json);
            }

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();

            Directory.CreateDirectory(OutputDir);
            var builds = new[] { new AssetBundleBuild { assetBundleName = BundleName, assetNames = prefabs.ToArray() } };
            var manifest = BuildPipeline.BuildAssetBundles(OutputDir, builds,
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);
            if (manifest == null)
            {
                Debug.LogError("[PvZPlantFoodBuilder] BuildAssetBundles failed.");
                EditorApplication.Exit(1);
                return;
            }

            Debug.Log($"[PvZPlantFoodBuilder] Built {BundleName} with {prefabs.Count} prefabs -> {OutputDir}");
        }

        static string BuildPrefab(Spec spec, string staged)
        {
            string root = $"{AssetRoot}/{spec.name}";
            Directory.CreateDirectory($"{root}/sprites");
            Directory.CreateDirectory($"{root}/sounds");

            var pivots = new Dictionary<string, Vector2>();
            foreach (var state in spec.states)
                foreach (var frame in state.frames)
                    pivots[frame.file] = new Vector2(frame.px, frame.py);

            foreach (var file in pivots.Keys) File.Copy(Path.Combine(staged, file), $"{root}/sprites/{file}", true);
            foreach (var sound in Directory.GetFiles(Path.Combine(staged, "sounds")))
                File.Copy(sound, $"{root}/sounds/{Path.GetFileName(sound)}", true);
            AssetDatabase.Refresh();

            var sprites = new Dictionary<string, Sprite>();
            // One batch: reimporting sprite by sprite refreshes the asset database each time.
            AssetDatabase.StartAssetEditing();
            foreach (var pair in pivots)
            {
                string path = $"{root}/sprites/{pair.Key}";
                var importer = (TextureImporter)AssetImporter.GetAtPath(path);
                importer.textureType = TextureImporterType.Sprite;
                importer.spriteImportMode = SpriteImportMode.Single;
                importer.alphaIsTransparency = true;
                importer.mipmapEnabled = false;
                importer.maxTextureSize = 4096;
                // DXT5, as the plants' own bundles (BC7 takes many times as long to compress).
                importer.textureCompression = TextureImporterCompression.Compressed;

                var settings = new TextureImporterSettings();
                importer.ReadTextureSettings(settings);
                settings.spriteAlignment = (int)SpriteAlignment.Custom;
                settings.spritePivot = pair.Value;
                settings.spritePixelsPerUnit = 1f;
                importer.SetTextureSettings(settings);
                importer.SaveAndReimport();
            }
            AssetDatabase.StopAssetEditing();
            foreach (var file in pivots.Keys) sprites[file] = AssetDatabase.LoadAssetAtPath<Sprite>($"{root}/sprites/{file}");

            var controller = AnimatorController.CreateAnimatorControllerAtPath($"{root}/ac.controller");
            var machine = controller.layers[0].stateMachine;
            var states = new Dictionary<string, AnimatorState>();
            foreach (var state in spec.states)
            {
                var clip = new AnimationClip { frameRate = state.fps };
                var keys = state.frames.Select((f, i) => new ObjectReferenceKeyframe { time = i / state.fps, value = sprites[f.file] }).ToArray();
                AnimationUtility.SetObjectReferenceCurve(clip, EditorCurveBinding.PPtrCurve("", typeof(SpriteRenderer), "m_Sprite"), keys);

                var clipSettings = AnimationUtility.GetAnimationClipSettings(clip);
                clipSettings.loopTime = state.loop;
                AnimationUtility.SetAnimationClipSettings(clip, clipSettings);

                var events = state.events.Select(e => new AnimationEvent
                {
                    time = e.frame / state.fps,
                    functionName = e.function,
                    objectReferenceParameter = string.IsNullOrEmpty(e.sound) ? null : AssetDatabase.LoadAssetAtPath<AudioClip>($"{root}/{e.sound}"),
                }).ToArray();
                if (events.Any(e => e.functionName == "PlaySound" && e.objectReferenceParameter == null))
                    Debug.LogError($"[PvZPlantFoodBuilder] {spec.name}/{state.name}: a sound did not load.");
                AnimationUtility.SetAnimationEvents(clip, events);

                AssetDatabase.CreateAsset(clip, $"{root}/{state.name}.anim");
                var animatorState = machine.AddState(state.name);
                animatorState.motion = clip;
                states[state.name] = animatorState;
            }

            machine.defaultState = states[spec.states[0].name];
            foreach (var state in spec.states.Where(s => !string.IsNullOrEmpty(s.next)))
            {
                var transition = states[state.name].AddTransition(states[state.next]);
                transition.hasExitTime = true;
                transition.exitTime = 1f;
                transition.duration = 0f;
                transition.hasFixedDuration = true;
            }

            EditorUtility.SetDirty(controller);
            AssetDatabase.SaveAssets();

            var go = new GameObject(spec.name);
            var anim = new GameObject("anim");
            anim.transform.SetParent(go.transform);
            anim.AddComponent<SpriteRenderer>().sprite = sprites[spec.states[0].frames[0].file];
            anim.AddComponent<AudioSource>().playOnAwake = false;
            anim.AddComponent<Animator>().runtimeAnimatorController = controller;

            string prefab = $"{root}/{spec.name}.prefab";
            PrefabUtility.SaveAsPrefabAsset(go, prefab);
            UnityEngine.Object.DestroyImmediate(go);
            Debug.Log($"[PvZPlantFoodBuilder] {spec.name}: {states.Count} states, {sprites.Count} sprites");
            return prefab;
        }
    }
}
