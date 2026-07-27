using System;
using CaptainParty.Sync;
using Mafi;
using Mafi.Core;
using Mafi.Core.GameLoop;
using Mafi.Core.Prototypes;
using Mafi.Localization;
using Mafi.Unity.InputControl;
using Mafi.Unity.Ui.Hud;
using Mafi.Unity.UiStatic.Toolbar;
using Mafi.Unity.UiToolkit;
using Mafi.Unity.UiToolkit.Library;
using UnityEngine;

namespace CaptainParty.Ui
{
    /// <summary>
    /// The "Trade with Friends" window and its toolbar button.
    /// </summary>
    /// <remarks>
    /// A window of our own rather than a tab inside the game's trade window. The trade window is built on demand
    /// by something the resolver never exposes, so there is nothing a mod can reach to add a tab to; the only way
    /// in would be patching game code. Every other Captain of Industry mod that adds an interface does it this
    /// way - own window, own tabs, reached from a toolbar button - so this follows the grain of the game instead
    /// of fighting it.
    /// </remarks>
    public sealed class FriendsWindow
    {
        /// <summary>Places the button after the game's own main-menu entries rather than among them.</summary>
        /// <summary>Just before the game's Trade button, which sits at 440.</summary>
        private const float TOOLBAR_ORDER = 430f;

        private readonly UiRoot m_uiRoot;
        private readonly Window m_window;
        private readonly TradeTabContent m_content;

        public FriendsWindow(PartyService service, ProtosDb protosDb, UnlockedProtosDbForUi unlockedProtos, UiRoot uiRoot, IGameLoopEvents gameLoop, ToolbarHud toolbar)
        {
            m_uiRoot = uiRoot;
            m_content = new TradeTabContent(service, protosDb, unlockedProtos);

            m_window = new Window("Trade with Friends".AsLoc(), false);
            m_window.MakeMovableAndEnablePositionSaving();
            // Content goes into Body, not into the window itself. Window.Add appends a sibling of the frame, so
            // everything added that way renders outside and below it - which is what kept happening. The game's
            // own windows all use Body.Add.
            // Sizing follows the same pattern the game uses: a max width in px, height driven by content, and a
            // percentage cap so the window still fits on small screens.
            m_window.WindowSize(520.px(), Px.Auto).WindowMaxHeight(Percent.Eighty);

            m_window.Body.Add(m_content.Root);

            gameLoop.RenderUpdate.AddNonSaveable(this, onRenderUpdate);

            tryAddToolbarButton(toolbar);
        }

        private void tryAddToolbarButton(ToolbarHud toolbar)
        {
            if (toolbar == null)
            {
                Log.Warning("CaptainParty: no toolbar, the Trade with Friends button cannot be added.");

                return;
            }

            try
            {
                toolbar.AddMainMenuButton(
                    "Trade with Friends".AsLoc(),
                    new FriendsToolbarController(Open, Close),
                    "Assets/Unity/UserInterface/Hud/HudMenu.png",
                    TOOLBAR_ORDER,
                    // A registered binding rather than a key polled behind the game's back: it shows up in the
                    // controls settings and the player can rebind it.
                    _ => KeyBindings.FromKey(KbCategory.Tools, ShortcutMode.Game, KeyCode.F4));

                Log.Info("CaptainParty: added the Trade with Friends toolbar button (F4).");
            }
            catch (Exception ex)
            {
                Log.Warning($"CaptainParty: could not add the toolbar button ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private void onRenderUpdate(GameTime time)
        {
            if (m_window.IsOpen)
            {
                m_content.Refresh();
            }
        }

        public void Open()
        {
            if (!m_window.IsOpen)
            {
                m_window.Open(m_uiRoot, UiLayer.GENERAL);
            }
        }

        public void Close()
        {
            if (m_window.IsOpen)
            {
                m_window.Close();
            }
        }

        /// <summary>
        /// Connects the toolbar button to the window: the toolbar activates an item when its button is pressed and
        /// deactivates it when something else takes over.
        /// </summary>
        private sealed class FriendsToolbarController : IToolbarItemController
        {
            private readonly Action m_open;
            private readonly Action m_close;

            public FriendsToolbarController(Action open, Action close)
            {
                m_open = open;
                m_close = close;
            }

            public ControllerConfig Config => ControllerConfig.Window;

            /// <summary>Always offered: trading with friends does not depend on anything being unlocked.</summary>
            public bool IsVisible => true;

            public bool DeactivateShortcutsIfNotVisible => false;

            public event Action<IToolbarItemController> VisibilityChanged
            {
                add { }
                remove { }
            }

            public void Activate()
            {
                m_open();
            }

            public void Deactivate()
            {
                m_close();
            }

            /// <summary>False: the window consumes no raw input, so the game keeps handling it normally.</summary>
            public bool InputUpdate()
            {
                return false;
            }
        }
    }
}
