// Harbour Party - a Captain of Industry mod.
// Copyright (c) 2023-2026 Fox. Licensed under COI-Open 1.0; see LICENSE.
// https://www.captain-of-industry.com/modding-policy

using System;
using HarbourParty.Sync;
using Mafi;
using Mafi.Core;
using Mafi.Core.GameLoop;
using Mafi.Base;
using Mafi.Core.Buildings.Cargo;
using Mafi.Core.Prototypes;
using Mafi.Localization;
using Mafi.Unity.InputControl;
using Mafi.Unity;
using Mafi.Unity.Ui.Hud;
using Mafi.Unity.UiStatic.Toolbar;
using Mafi.Unity.UiToolkit;
using Mafi.Unity.UiToolkit.Library;
using UnityEngine;

namespace HarbourParty.Ui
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
        /// <summary>Shown in the window title and registered as a rebindable binding.</summary>
        private const KeyCode TOGGLE_KEY = KeyCode.F4;

        /// <summary>Our wheel, shipped in the mod's asset bundle.</summary>
        private const string ICON_PATH = "Assets/HarbourParty/Wheel.png";

        /// <summary>Stock icon if the bundle is missing, so the button still works.</summary>
        private const string FALLBACK_ICON_PATH = "Assets/Unity/UserInterface/Toolbar/CargoShip.svg";

        private const float TOOLBAR_ORDER = 430f;

        private readonly UiRoot m_uiRoot;
        private readonly Window m_window;
        private readonly TradeTabContent m_content;

        private readonly UnlockedProtosDbForUi m_unlockedProtos;
        private readonly ProtosDb m_protosDb;
        private FriendsToolbarController m_controller;
        private readonly string m_iconPath;

        public FriendsWindow(
            PartyService service,
            ProtosDb protosDb,
            UnlockedProtosDbForUi unlockedProtos,
            UiRoot uiRoot,
            IGameLoopEvents gameLoop,
            ToolbarHud toolbar,
            AssetsDb assetsDb)
        {
            m_uiRoot = uiRoot;
            m_protosDb = protosDb;
            m_unlockedProtos = unlockedProtos;
            m_content = new TradeTabContent(service, protosDb, unlockedProtos);

            // Our bundled wheel when the asset bundle loaded, otherwise a stock icon so the button still works.
            m_iconPath = assetsDb != null && assetsDb.ContainsAsset(ICON_PATH) ? ICON_PATH : FALLBACK_ICON_PATH;

            m_window = new Window("Trade with Friends".AsLoc(), false);
            m_window.MakeMovableAndEnablePositionSaving();

            // The game renders this as a keycap next to the title, the way the Trade window shows F3.
            m_window.ShortcutToShow(KeyBindings.FromKey(KbCategory.Tools, ShortcutMode.Game, TOGGLE_KEY));

            // WindowSize sets the MAXIMUM size, so content taller than it must live in a scroller or it spills
            // outside the frame. Content goes to Body, not to the window itself.
            m_window.WindowSize(520.px(), Px.Auto).WindowMaxHeight(Percent.Eighty);
            m_window.Body.Add(m_content.Root);

            gameLoop.RenderUpdate.AddNonSaveable(this, onRenderUpdate);

            tryAddToolbarButton(toolbar);
        }

        private void tryAddToolbarButton(ToolbarHud toolbar)
        {
            if (toolbar == null)
            {
                Log.Warning("HarbourParty: no toolbar, the Trade with Friends button cannot be added.");

                return;
            }

            try
            {
                m_controller = new FriendsToolbarController(Open, Close, isTradeDockUnlocked);

                toolbar.AddMainMenuButton(
                    "Trade with Friends".AsLoc(),
                    m_controller,
                    m_iconPath,
                    TOOLBAR_ORDER,
                    _ => KeyBindings.FromKey(KbCategory.Tools, ShortcutMode.Game, TOGGLE_KEY));

                Log.Info($"HarbourParty: added the Trade with Friends toolbar button ({TOGGLE_KEY}).");
            }
            catch (Exception ex)
            {
                Log.Warning($"HarbourParty: could not add the toolbar button ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private void onRenderUpdate(GameTime time)
        {
            // The toolbar asks once and then listens, so the change has to be pushed when the research lands.
            m_controller?.RefreshVisibility();

            if (m_window.IsOpen)
            {
                m_content.Refresh();
            }
        }

        /// <summary>
        /// Whether trading with friends is available yet.
        /// </summary>
        /// <remarks>
        /// Gated on the Trade dock research rather than on having built one: the feature is about the same
        /// capability the dock represents, and a player who has researched it but not yet built should still see
        /// that the option exists.
        /// </remarks>
        private bool isTradeDockUnlocked()
        {
            if (m_unlockedProtos == null)
            {
                return true;
            }

            if (!m_protosDb.TryGetProto<TradeDockProto>(Ids.Buildings.TradeDock, out var proto))
            {
                // No dock prototype at all (heavily modded game): do not hide the feature over it.
                return true;
            }

            return m_unlockedProtos.IsUnlocked(proto);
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
            private readonly Func<bool> m_isVisible;

            private bool m_lastVisible;

            public FriendsToolbarController(Action open, Action close, Func<bool> isVisible)
            {
                m_open = open;
                m_close = close;
                m_isVisible = isVisible;
                m_lastVisible = isVisible();
            }

            /// <summary>Fires the toolbar's event when availability changes, so the button appears on research.</summary>
            public void RefreshVisibility()
            {
                var visible = m_isVisible();

                if (visible == m_lastVisible)
                {
                    return;
                }

                m_lastVisible = visible;

                m_visibilityChanged?.Invoke(this);
            }

            public ControllerConfig Config => ControllerConfig.Window;

            public bool IsVisible => m_isVisible();

            public bool DeactivateShortcutsIfNotVisible => false;

            private Action<IToolbarItemController> m_visibilityChanged;

            public event Action<IToolbarItemController> VisibilityChanged
            {
                add { m_visibilityChanged += value; }
                remove { m_visibilityChanged -= value; }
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
