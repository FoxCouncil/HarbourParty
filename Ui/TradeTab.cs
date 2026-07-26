using System;
using System.Collections.Generic;
using System.Reflection;
using CaptainParty.Sync;
using Mafi;
using Mafi.Core;
using Mafi.Core.GameLoop;
using Mafi.Core.Prototypes;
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
        /// <summary>Index of our tab, so the dock button can jump straight to it.</summary>
        private int m_tabIndex = -1;

        private TabContainer m_tabs;
        private TradeWindow m_window;

        /// <summary>Frames between attempts to find the trade window. It only appears when a dock is opened.</summary>
        private const int RETRY_FRAMES = 30;

        private readonly PartyService m_service;
        private readonly DependencyResolver m_resolver;
        private readonly TradeTabContent m_content;

        private int m_frameCounter;
        private bool m_injected;
        private bool m_gaveUp;

        public TradeTab(PartyService service, DependencyResolver resolver, IGameLoopEvents gameLoop, ProtosDb protosDb)
        {
            m_service = service;
            m_resolver = resolver;
            m_content = new TradeTabContent(service, protosDb);

            gameLoop.RenderUpdate.AddNonSaveable(this, onRenderUpdate);
        }

        private void onRenderUpdate(GameTime time)
        {
            if (m_gaveUp)
            {
                return;
            }

            if (m_injected)
            {
                m_content.Refresh();

                return;
            }

            if (++m_frameCounter < RETRY_FRAMES)
            {
                return;
            }

            m_frameCounter = 0;

            tryInject();
        }

        /// <summary>
        /// Locates the game's trade window.
        /// </summary>
        /// <remarks>
        /// The window is not a registered dependency: <see cref="TradeWindow.Controller"/> owns it and builds it
        /// the first time trading is opened. Asking the resolver for an already-resolved instance therefore never
        /// succeeds, which is why the tab silently never appeared. Looking through the controller finds the real
        /// instance once it exists.
        /// </remarks>
        private TradeWindow findTradeWindow()
        {
            var controller = m_resolver.GetResolvedInstance<TradeWindow.Controller>();

            if (!controller.HasValue)
            {
                return null;
            }

            foreach (var field in typeof(TradeWindow.Controller).GetFields(BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (typeof(TradeWindow).IsAssignableFrom(field.FieldType))
                {
                    return field.GetValue(controller.Value) as TradeWindow;
                }
            }

            return null;
        }

        private void tryInject()
        {
            try
            {
                var window = findTradeWindow();

                if (window == null)
                {
                    // The window is built lazily the first time the player opens trading; keep waiting.
                    return;
                }

                var tabsField = typeof(TradeWindow).GetField("m_tabsContainer", BindingFlags.NonPublic | BindingFlags.Instance);

                if (tabsField == null)
                {
                    m_gaveUp = true;

                    Log.Warning("CaptainParty: TradeWindow has no m_tabsContainer field; the Friends tab cannot be added.");

                    return;
                }

                if (!(tabsField.GetValue(window) is TabContainer tabs))
                {
                    return;
                }

                tabs.AddTab("Friends".AsLoc(), m_content.Root, null, null, false, true, false, null);

                m_injected = true;
                m_tabs = tabs;
                m_window = window;

                Log.Info("CaptainParty: added the Friends tab to the trade window.");
            }
            catch (Exception ex)
            {
                m_gaveUp = true;

                Log.Warning($"CaptainParty: could not add the trade tab ({ex.GetType().Name}: {ex.Message}).");
            }
        }

    }
}
