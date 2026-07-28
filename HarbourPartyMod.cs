// Harbour Party - a Captain of Industry mod.
// Copyright (c) 2023-2026 Fox. Licensed under COI-Open 1.0; see LICENSE.
// https://www.captain-of-industry.com/modding-policy

using System;
using System.Collections.Generic;
using HarbourParty.Sync;
using HarbourParty.Ui;
using Mafi;
using Mafi.Collections;
using Mafi.Core;
using Mafi.Core.Buildings.Cargo;
using Mafi.Core.Entities;
using Mafi.Core.Game;
using Mafi.Core.GameLoop;
using Mafi.Core.Input;
using Mafi.Core.Mods;
using Mafi.Core.Prototypes;
using Mafi.Unity.InputControl;
using Mafi.Unity;
using Mafi.Unity.Ui.Hud;
using Mafi.Unity.UiToolkit;

namespace HarbourParty
{
    /// <summary>
    /// Implements <see cref="IMod"/> directly rather than deriving <see cref="DataOnlyMod"/>: the latter seals
    /// RegisterDependencies and Initialize, which is where the session/networking services have to be wired up.
    /// </summary>
    public sealed class HarbourPartyMod : IMod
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
        private FriendsWindow m_friendsWindow;
        private IGameLoopEvents m_gameLoop;
        private DependencyResolver m_resolver;

        public HarbourPartyMod(ModManifest manifest)
        {
            Manifest = manifest;
            JsonConfig = new ModJsonConfig(this);

            // Log output goes to the game log and can be mirrored to the in-game console with `also_log_to_console`.
            Log.Info($"HarbourParty {manifest.Version}: constructed");
        }

        public void RegisterPrototypes(ProtoRegistrator registrator)
        {
            Log.Info("HarbourParty: registering prototypes");

            registrator.RegisterAllProducts();
        }

        public void RegisterDependencies(DependencyResolverBuilder depBuilder, ProtosDb protosDb, bool gameWasLoaded)
        {
        }

        public void EarlyInit(DependencyResolver resolver)
        {
        }

        public void Initialize(DependencyResolver resolver, bool gameWasLoaded)
        {
            // Nothing is resolved here on purpose. IMod.Initialize runs while the game is still being assembled,
            // and asking the resolver for UI or entity services at that point forces them to be built out of
            // order - which crashed the game inside TreeHarvesterMbFactory while renderers were still coming up.
            // Everything is deferred to the first render frame, by which time the world is fully constructed.
            m_gameLoop = resolver.Resolve<IGameLoopEvents>();
            m_resolver = resolver;

            m_gameLoop.RenderUpdate.AddNonSaveable(this, onFirstRenderUpdate);
        }

        /// <summary>
        /// Builds everything once, on the first rendered frame, then unsubscribes.
        /// </summary>
        private void onFirstRenderUpdate(GameTime time)
        {
            m_gameLoop.RenderUpdate.RemoveNonSaveable(this, onFirstRenderUpdate);

            // Headless determinism-verification games have no UI and no player. Opening sockets and broadcasting
            // on the network there would be pure noise, so the whole service is skipped.
            if (!hasUserInterface(m_resolver))
            {
                Log.Info("HarbourParty: no user interface, skipping the party service.");

                return;
            }

            try
            {
                m_partyService = new PartyService(
                    m_resolver.Resolve<ProtosDb>(),
                    new WorldGoods(m_resolver.Resolve<IEntitiesManager>(), m_resolver.Resolve<TradeDockManager>()),
                    m_gameLoop,
                    GameVersion.FULL_VERSION,
                    buildModSetFingerprint(m_resolver),
                    buildSaveKey(m_resolver));

                tryCreateUi(m_resolver, m_gameLoop);
            }
            catch (Exception ex)
            {
                Log.Warning($"HarbourParty: failed to start ({ex.GetType().Name}: {ex.Message}). The game is unaffected.");
            }
        }

        private static bool hasUserInterface(DependencyResolver resolver)
        {
            try
            {
                return resolver.Resolve<UiRoot>() != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void tryCreateUi(DependencyResolver resolver, IGameLoopEvents gameLoop)
        {
            try
            {
                var uiRoot = resolver.Resolve<UiRoot>();

                if (uiRoot == null)
                {
                    Log.Info("HarbourParty: no UI root, running headless without the Friends window.");

                    return;
                }

                m_friendsWindow = new FriendsWindow(m_partyService, resolver.Resolve<ProtosDb>(), resolver.Resolve<UnlockedProtosDbForUi>(), uiRoot, gameLoop, tryResolveToolbar(resolver), uiRoot.AssetsDb);
            }
            catch (Exception ex)
            {
                Log.Info($"HarbourParty: Friends window not created ({ex.GetType().Name}: {ex.Message}). This is expected in a headless game.");
            }
        }

        /// <summary>
        /// The toolbar is optional: without it the window simply has no button, which is worth a warning rather
        /// than a failed load.
        /// </summary>
        private ToolbarHud tryResolveToolbar(DependencyResolver resolver)
        {
            try
            {
                return resolver.Resolve<ToolbarHud>();
            }
            catch (Exception ex)
            {
                Log.Info($"HarbourParty: no toolbar available ({ex.GetType().Name}).");

                return null;
            }
        }

        /// <summary>
        /// A stable key for the current playthrough, used to keep needs lists apart.
        /// </summary>
        /// <remarks>
        /// The save name alone is not unique - two saves can share one - so the world's master random seed is
        /// mixed in, which is fixed for a playthrough and differs between them.
        /// </remarks>
        private string buildSaveKey(DependencyResolver resolver)
        {
            try
            {
                var name = resolver.Resolve<GameNameConfig>()?.GameName ?? "game";
                var seed = resolver.Resolve<RandomSeedConfig>()?.MasterRandomSeed ?? "seed";

                return $"{name}-{seed}";
            }
            catch (Exception ex)
            {
                Log.Info($"HarbourParty: could not identify the save ({ex.GetType().Name}); needs will be shared.");

                return "default";
            }
        }

        /// <summary>
        /// Identity two captains must share to trade.
        /// </summary>
        /// <remarks>
        /// This mod's id and nothing else, deliberately.
        ///
        /// Requiring identical mod lists meant one player owning the Supporter DLC could never pair with one who
        /// did not - they simply never appeared to each other, with no error.
        ///
        /// The mod's own version is left out too. Compatibility here means "both sides speak the same wire
        /// format", and <see cref="ProtocolConstants.PROTOCOL_VERSION"/> already says that precisely. Folding the
        /// release version in as well made every release fragment the players: a build that only moved a button
        /// would stop two friends trading, for no reason either of them could see. The protocol version is what
        /// gets bumped when the wire actually changes.
        /// </remarks>
        private string buildModSetFingerprint(DependencyResolver resolver)
        {
            return Manifest.Id;
        }

        public void MigrateJsonConfig(VersionSlim savedVersion, Dict<string, object> savedValues)
        {
        }

        public void Dispose()
        {
            m_partyService?.Shutdown();
            m_partyService = null;
            m_friendsWindow = null;

        }
    }
}
