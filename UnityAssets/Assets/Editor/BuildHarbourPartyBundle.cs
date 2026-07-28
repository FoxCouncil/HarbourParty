// Harbour Party - a Captain of Industry mod.
// Copyright (c) 2023-2026 Fox. Licensed under COI-Open 1.0; see LICENSE.
// https://www.captain-of-industry.com/modding-policy

using System.IO;
using UnityEditor;
using UnityEngine;

namespace HarbourParty.EditorTools
{
    /// <summary>
    /// Builds the mod's asset bundle.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Captain of Industry resolves every icon path inside an asset bundle - a mod cannot hand it a loose file.
    /// <c>IAlternativeAssetLoader</c> looks like a way around that but is only consulted for paths already
    /// registered in a bundle, and <c>SetAssetOverrideRootPath</c> replaces existing game assets globally. A
    /// bundle is the only way to add a genuinely new asset.
    /// </para>
    /// <para>
    /// Must be built with the same Unity version the game ships (6000.3.19f1): bundles are serialisation-version
    /// locked and one built by a different editor will fail to load rather than render incorrectly.
    /// </para>
    /// <para>
    /// Run headless:
    /// <code>
    /// Unity.exe -batchmode -quit -projectPath &lt;UnityAssets&gt; -executeMethod HarbourParty.EditorTools.BuildHarbourPartyBundle.Build
    /// </code>
    /// </para>
    /// </remarks>
    public static class BuildHarbourPartyBundle
    {
        /// <summary>Bundle name. The game loads bundles by directory, so this only has to be unique among ours.</summary>
        private const string BUNDLE_NAME = "harbourparty";

        /// <summary>Where the mod expects bundles; the game auto-registers this folder for every mod.</summary>
        private const string OUTPUT_DIR = "../AssetBundles";

        [MenuItem("Harbour Party/Build Asset Bundle")]
        public static void Build()
        {
            // Textures default to compressed formats sized for 3D. UI icons want the source pixels and an alpha
            // channel, so the importer is configured explicitly rather than left on defaults.
            foreach (var guid in AssetDatabase.FindAssets("t:Texture2D", new[] { "Assets/HarbourParty" }))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var importer = AssetImporter.GetAtPath(path) as TextureImporter;

                if (importer == null)
                {
                    continue;
                }

                importer.textureType = TextureImporterType.Sprite;
                importer.alphaIsTransparency = true;
                importer.mipmapEnabled = true;
                importer.filterMode = FilterMode.Trilinear;
                importer.assetBundleName = BUNDLE_NAME;

                importer.SaveAndReimport();

                Debug.Log($"HarbourParty: staged '{path}' into bundle '{BUNDLE_NAME}'.");
            }

            var output = Path.GetFullPath(Path.Combine(Application.dataPath, "..", OUTPUT_DIR));

            Directory.CreateDirectory(output);

            var manifest = BuildPipeline.BuildAssetBundles(
                output,
                BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.StandaloneWindows64);

            if (manifest == null)
            {
                Debug.LogError("HarbourParty: asset bundle build failed.");

                return;
            }

            foreach (var name in manifest.GetAllAssetBundles())
            {
                Debug.Log($"HarbourParty: built bundle '{name}' into {output}");
            }
        }
    }
}
