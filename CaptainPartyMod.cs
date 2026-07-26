using CaptainParty.Sync;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Game;
using Mafi.Core.Input;
using Mafi.Core.Mods;
using Mafi.Core.Prototypes;

namespace CaptainParty
{
    /// <summary>
    /// Implements <see cref="IMod"/> directly rather than deriving <see cref="DataOnlyMod"/>: the latter seals
    /// RegisterDependencies and Initialize, which is where the session/networking services have to be wired up.
    /// </summary>
    public sealed class CaptainPartyMod : IMod
    {
        public ModManifest Manifest { get; }

        /// <summary>
        /// False on purpose. The netcode is part of the simulation, so this mod must also be instantiated in
        /// headless games such as determinism verification.
        /// </summary>
        public bool IsUiOnly => false;

        public Option<IConfig> ModConfig { get; set; }

        public ModJsonConfig JsonConfig { get; }

        public CaptainPartyMod(ModManifest manifest)
        {
            Manifest = manifest;
            JsonConfig = new ModJsonConfig(this);

            // Log output goes to the game log and can be mirrored to the in-game console with `also_log_to_console`.
            Log.Info($"CaptainParty {manifest.Version}: constructed");
        }

        public void RegisterPrototypes(ProtoRegistrator registrator)
        {
            Log.Info("CaptainParty: registering prototypes");

            registrator.RegisterAllProducts();

            registrator.RegisterData<CaptainPartyData>();
        }

        public void RegisterDependencies(DependencyResolverBuilder depBuilder, ProtosDb protosDb, bool gameWasLoaded)
        {
        }

        public void EarlyInit(DependencyResolver resolver)
        {
        }

        public void Initialize(DependencyResolver resolver, bool gameWasLoaded)
        {
            var serializer = new CommandSerializer(resolver.Resolve<SpecialSerializerFactories>());

            CommandTap.Attach(resolver.Resolve<IInputScheduler>(), serializer);
        }

        public void MigrateJsonConfig(VersionSlim savedVersion, Dict<string, object> savedValues)
        {
        }

        public void Dispose()
        {
            Log.Info(CommandTap.BuildReport());
        }
    }
}
