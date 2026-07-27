using System.IO;
using Mafi;
using Mafi.Unity;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CaptainParty.Ui
{
    /// <summary>
    /// Serves this mod's images straight from its own folder, without an asset bundle.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every icon path the game uses resolves inside a Unity asset bundle, which a mod can only build with the
    /// Unity editor. <see cref="AssetsDb.SetAlternativeAssetLoader"/> exists to bypass that - the game itself uses
    /// it in the editor to link assets directly - so a mod can answer for its own paths and let everything else
    /// fall through to the normal bundle lookup.
    /// </para>
    /// <para>
    /// Only paths under <see cref="PREFIX"/> are claimed. Answering for anything else would shadow the game's own
    /// assets.
    /// </para>
    /// </remarks>
    public sealed class ModAssetLoader : IAlternativeAssetLoader
    {
        /// <summary>Virtual folder our asset paths live under, e.g. "CaptainParty/Icon.png".</summary>
        public const string PREFIX = "CaptainParty/";

        private readonly string m_modRootPath;

        public ModAssetLoader(string modRootPath)
        {
            m_modRootPath = modRootPath;
        }

        public bool ContainsAsset(string assetPath)
        {
            return assetPath != null
                && assetPath.StartsWith(PREFIX)
                && File.Exists(resolve(assetPath));
        }

        public bool TryLoadAsset<T>(string path, out T asset) where T : Object
        {
            asset = default;

            if (!ContainsAsset(path))
            {
                return false;
            }

            try
            {
                var bytes = File.ReadAllBytes(resolve(path));

                // Created at 2x2 because LoadImage replaces the dimensions with the real ones from the file.
                var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);

                if (!texture.LoadImage(bytes))
                {
                    return false;
                }

                if (asset is Texture2D || typeof(T) == typeof(Texture2D))
                {
                    asset = (T)(object)texture;

                    return true;
                }

                if (typeof(T) == typeof(Sprite))
                {
                    var sprite = Sprite.Create(
                        texture,
                        new Rect(0, 0, texture.width, texture.height),
                        new Vector2(0.5f, 0.5f));

                    asset = (T)(object)sprite;

                    return true;
                }

                return false;
            }
            catch (System.Exception ex)
            {
                Log.Warning($"CaptainParty: could not load '{path}': {ex.Message}");

                return false;
            }
        }

        private string resolve(string assetPath)
        {
            return Path.Combine(m_modRootPath, assetPath.Substring(PREFIX.Length));
        }
    }
}
