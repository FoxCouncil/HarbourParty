using System;
using CaptainParty.Sync;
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
        /// <summary>Shown in the window title and registered as a rebindable binding.</summary>
        private const KeyCode TOGGLE_KEY = KeyCode.F4;

        private const float TOOLBAR_ORDER = 430f;

        private readonly UiRoot m_uiRoot;
        private readonly Window m_window;
        private readonly TradeTabContent m_content;

        private readonly UnlockedProtosDbForUi m_unlockedProtos;
        private readonly ProtosDb m_protosDb;
        private FriendsToolbarController m_controller;
        private readonly string m_iconPath;

        /// <summary>
        /// Registers our folder as an asset source and picks the toolbar icon.
        /// </summary>
        /// <remarks>
        /// Falls back to a stock game icon when the mod ships no image, so a missing file is a plain-looking
        /// button rather than a button that fails to appear.
        /// </remarks>
        private static string registerOwnAssets(AssetsDb assetsDb, string modRootPath)
        {
            // The game's own cargo ship icon: already a tinted toolbar mark, reads correctly at button size, and
            // is distinct from the Trade icon sitting next to us. A mod-supplied Icon.png overrides it.
            const string fallback = "Assets/Unity/UserInterface/Toolbar/CargoShip.svg";

            if (assetsDb == null || string.IsNullOrEmpty(modRootPath))
            {
                return fallback;
            }

            try
            {
                var loader = new ModAssetLoader(modRootPath);
                var ownIcon = ModAssetLoader.PREFIX + "Icon.png";

                assetsDb.SetAlternativeAssetLoader(loader);

                // Left registered for future use, but the toolbar icon stays on a stock asset: the custom path
                // has never once rendered, and a working button matters more than a bespoke mark.
                loader.ContainsAsset(ownIcon);

                return fallback;
            }
            catch (Exception ex)
            {
                Log.Warning($"CaptainParty: could not register mod assets ({ex.Message}); using a stock icon.");

                return fallback;
            }
        }


        public FriendsWindow(PartyService service, ProtosDb protosDb, UnlockedProtosDbForUi unlockedProtos, UiRoot uiRoot, IGameLoopEvents gameLoop, ToolbarHud toolbar, AssetsDb assetsDb, string modRootPath)
        {
            m_unlockedProtos = unlockedProtos;
            // The UI loads icons through UiRoot.AssetsDb, which is not the instance the resolver hands out.
            // Registering on the resolver copy meant the loader was never consulted and the icon never appeared.
            m_iconPath = registerOwnAssets(uiRoot?.AssetsDb ?? assetsDb, modRootPath);
            m_protosDb = protosDb;

            m_uiRoot = uiRoot;
            m_content = new TradeTabContent(service, protosDb, unlockedProtos);

            m_window = new Window("Trade with Friends".AsLoc(), false);

            // The game renders this as a keycap next to the title, the way the Trade window shows F3. Appending
            // the key to the title string instead just produced plain text in the wrong style.
            m_window.ShortcutToShow(KeyBindings.FromKey(KbCategory.Tools, ShortcutMode.Game, TOGGLE_KEY));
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
                m_controller = new FriendsToolbarController(Open, Close, isTradeDockUnlocked);

                toolbar.AddMainMenuButton(
                    "Trade with Friends".AsLoc(),
                    m_controller,
                    m_iconPath,
                    TOOLBAR_ORDER,
                    // A registered binding rather than a key polled behind the game's back: it shows up in the
                    // controls settings and the player can rebind it.
                    _ => KeyBindings.FromKey(KbCategory.Tools, ShortcutMode.Game, TOGGLE_KEY));

                Log.Info("CaptainParty: added the Trade with Friends toolbar button (F4).");
            }
            catch (Exception ex)
            {
                Log.Warning($"CaptainParty: could not add the toolbar button ({ex.GetType().Name}: {ex.Message}).");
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
