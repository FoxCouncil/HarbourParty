using System;
using CaptainParty.Sync;
using CaptainParty.Ui;
using Mafi;
using Mafi.Collections;
using Mafi.Core.Game;
using Mafi.Core.GameLoop;
using Mafi.Core.Input;
using Mafi.Core.Mods;
using Mafi.Core.Prototypes;
using Mafi.Unity.Ui.Hud;
using Mafi.Unity.UiToolkit;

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

        private PartyService m_partyService;
        private PartyWindow m_partyWindow;
        private TradeTab m_tradeTab;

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

            var gameLoop = resolver.Resolve<IGameLoopEvents>();

            // The real game version, not the mod's: two peers on different game builds diverge immediately, and
            // rejecting that at the handshake is the entire point of the field.
            m_partyService = new PartyService(serializer, resolver.Resolve<IInputScheduler>(), gameLoop, GameVersion.FULL_VERSION, buildModSetFingerprint(resolver));

            tryCreateUi(resolver, gameLoop);
        }

        /// <summary>
        /// Builds the UI only when one exists.
        /// </summary>
        /// <remarks>
        /// This mod is not UI-only (the netcode belongs to the simulation), so it is also instantiated in headless
        /// games such as determinism verification. There is no <see cref="UiRoot"/> there, and the failure must be
        /// a skipped panel rather than a crashed game.
        /// </remarks>
        private void tryCreateUi(DependencyResolver resolver, IGameLoopEvents gameLoop)
        {
            try
            {
                var uiRoot = resolver.Resolve<UiRoot>();

                if (uiRoot == null)
                {
                    Log.Info("CaptainParty: no UI root, running headless without the party panel.");

                    return;
                }

                // The toolbar is optional: without it the panel is still reachable by hotkey.
                ToolbarHud toolbar = null;

                try
                {
                    toolbar = resolver.Resolve<ToolbarHud>();
                }
                catch (Exception ex)
                {
                    Log.Info($"CaptainParty: no toolbar available ({ex.GetType().Name}).");
                }

                m_partyWindow = new PartyWindow(m_partyService, uiRoot, gameLoop, toolbar);

                m_tradeTab = new TradeTab(m_partyService, resolver, gameLoop);
            }
            catch (Exception ex)
            {
                Log.Info($"CaptainParty: party panel not created ({ex.GetType().Name}: {ex.Message}). This is expected in a headless game.");
            }
        }

        /// <summary>
        /// Identifies the active mod set so mismatched peers are rejected at the handshake instead of desyncing
        /// later. Only this mod's identity for now; it must grow to cover every loaded mod before the check is
        /// actually trustworthy.
        /// </summary>
        private string buildModSetFingerprint(DependencyResolver resolver)
        {
            return $"{Manifest.Id}@{Manifest.Version}";
        }

        public void MigrateJsonConfig(VersionSlim savedVersion, Dict<string, object> savedValues)
        {
        }

        public void Dispose()
        {
            m_partyService?.Shutdown();
            m_partyService = null;
            m_partyWindow = null;
            m_tradeTab = null;

            Log.Info(CommandTap.BuildReport());
        }
    }
}
