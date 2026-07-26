using System;
using System.Collections.Generic;
using System.Reflection;
using CaptainParty.Sync;
using Mafi;
using Mafi.Core;
using Mafi.Core.GameLoop;
using Mafi.Localization;
using Mafi.Unity.Ui.Trading;
using Mafi.Unity.UiToolkit.Component;
using Mafi.Unity.UiToolkit.Library;

namespace CaptainParty.Ui
{
    /// <summary>
    /// Adds a "Captain Party" tab to the game's own trading dock window.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Trading with another captain belongs where trading already lives, rather than in a separate panel the
    /// player has to know about. <see cref="TradeWindow"/> keeps its tabs in a private
    /// <c>m_tabsContainer</c>, but <see cref="TabContainer.AddTab"/> itself is public, so reaching the field by
    /// reflection is enough - no patching of game code.
    /// </para>
    /// <para>
    /// The window is built by the game when the player first opens a trading dock, so injection is retried until
    /// it exists rather than done once at startup.
    /// </para>
    /// </remarks>
    public sealed class TradeTab
    {
        /// <summary>Frames between attempts to find the trade window. It only appears when a dock is opened.</summary>
        private const int RETRY_FRAMES = 30;

        private readonly PartyService m_service;
        private readonly DependencyResolver m_resolver;

        private Label m_partnersLabel;
        private Column m_content;
        private int m_frameCounter;
        private bool m_injected;
        private bool m_gaveUp;

        public TradeTab(PartyService service, DependencyResolver resolver, IGameLoopEvents gameLoop)
        {
            m_service = service;
            m_resolver = resolver;

            gameLoop.RenderUpdate.AddNonSaveable(this, onRenderUpdate);
        }

        private void onRenderUpdate(GameTime time)
        {
            if (m_injected || m_gaveUp)
            {
                updatePartners();

                return;
            }

            if (++m_frameCounter < RETRY_FRAMES)
            {
                return;
            }

            m_frameCounter = 0;

            tryInject();
        }

        private void tryInject()
        {
            try
            {
                var window = m_resolver.GetResolvedInstance<TradeWindow>();

                if (!window.HasValue)
                {
                    // The player has not opened a trading dock yet; keep waiting.
                    return;
                }

                var tabsField = typeof(TradeWindow).GetField("m_tabsContainer", BindingFlags.NonPublic | BindingFlags.Instance);

                if (tabsField == null)
                {
                    m_gaveUp = true;

                    Log.Warning("CaptainParty: TradeWindow has no m_tabsContainer field; the trade tab cannot be added.");

                    return;
                }

                if (!(tabsField.GetValue(window.Value) is TabContainer tabs))
                {
                    return;
                }

                tabs.AddTab("Captain Party".AsLoc(), buildContent(), null, null, false, true, false, null);

                m_injected = true;

                Log.Info("CaptainParty: added the trade tab to the trading dock window.");
            }
            catch (Exception ex)
            {
                m_gaveUp = true;

                Log.Warning($"CaptainParty: could not add the trade tab ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private UiComponent buildContent()
        {
            m_content = new Column(8);

            m_partnersLabel = new Label("Looking for captains on your network...".AsLoc());

            m_content.Add(m_partnersLabel);

            return m_content;
        }

        private void updatePartners()
        {
            if (m_partnersLabel == null)
            {
                return;
            }

            var peers = m_service.Session.DescribePeers();

            if (peers.Count == 0)
            {
                m_partnersLabel.Value("No captains found on your network yet.".AsLoc());

                return;
            }

            var lines = new List<string> { "Trading partners:" };

            foreach (var peer in peers)
            {
                lines.Add("  " + peer);
            }

            m_partnersLabel.Value(string.Join("\n", lines).AsLoc());
        }
    }
}
