using System.IO;
using UnityEditor;
using UnityEngine;

namespace PvZRip.Editor
{
    // The almanac background the ported plants use, in a bundle of our own, so Complete
    // Collection 2 does not need the original Complete Collection mod installed to load.
    // Needs Assets/almanac/backgrounds/pvz2_bg_egypt.png (ripped art, not tracked).
    public static class PvZCC2BackgroundBuilder
    {
        private const string OutputDir = "D:/PvZ2RipTest/bundles_bg";

        public static void Build()
        {
            Directory.CreateDirectory(OutputDir);
            AssetDatabase.Refresh();
            var builds = new[]
            {
                new AssetBundleBuild
                {
                    assetBundleName = "pvzcc2backgroundbundle",
                    assetNames = new[] { "Assets/almanac/backgrounds/pvz2_bg_egypt.png" }
                }
            };
            var manifest = BuildPipeline.BuildAssetBundles(OutputDir, builds,
                BuildAssetBundleOptions.ForceRebuildAssetBundle | BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);
            if (manifest == null) Debug.LogError("[PvZCC2BackgroundBuilder] build failed");
            EditorApplication.Exit(manifest == null ? 1 : 0);
        }
    }
}
