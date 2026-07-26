using System;
using CaptainParty.Protocol;
using CaptainParty.Sync;
using Mafi;
using Mafi.Core;
using Mafi.Core.GameLoop;
using Mafi.Localization;
using Mafi.Unity.InputControl;
using Mafi.Unity.Ui.Hud;
using Mafi.Unity.UiStatic.Toolbar;
using Mafi.Unity.UiToolkit;
using Mafi.Unity.UiToolkit.Component;
using Mafi.Unity.UiToolkit.Library;
using UnityEngine;

namespace CaptainParty.Ui
{
    /// <summary>
    /// The in-game party panel: host or join a session, and watch what is being exchanged.
    /// </summary>
    /// <remarks>
    /// Everything here touches Unity, so it must only ever be constructed when a real UI exists. The mod reports
    /// <c>IsUiOnly = false</c> (the netcode is part of the simulation), which means it is also instantiated in
    /// headless games such as determinism verification - where there is no <see cref="UiRoot"/> and building this
    /// would throw.
    /// </remarks>
    public sealed class PartyWindow
    {
        private const KeyCode TOGGLE_KEY = KeyCode.F9;

        /// <summary>Places the button after the game's own main-menu entries rather than among them.</summary>
        private const float TOOLBAR_ORDER = 100f;

        private readonly PartyService m_service;
        private readonly UiRoot m_uiRoot;
        private readonly Window m_window;

        private readonly Label m_statusLabel;
        private readonly Label m_peersLabel;
        private readonly Label m_countersLabel;
        private readonly TextField m_addressField;

        private string m_lastStatusRendered = string.Empty;

        public PartyWindow(PartyService service, UiRoot uiRoot, IGameLoopEvents gameLoop, ToolbarHud toolbar)
        {
            m_service = service;
            m_uiRoot = uiRoot;

            m_window = new Window("Captain Party".AsLoc(), false);
            m_window.MakeMovableAndEnablePositionSaving();
            m_window.WindowWidth(420);

            var column = new Column(8);

            m_statusLabel = new Label("Not connected".AsLoc());
            m_peersLabel = new Label("No peers".AsLoc());
            m_countersLabel = new Label("-".AsLoc());

            m_addressField = new TextField();
            m_addressField.Text("127.0.0.1");
            m_addressField.Placeholder("host address".AsLoc());

            var buttons = new Row(8);
            buttons.Add(new ButtonText("Host".AsLoc(), onHostClicked));
            buttons.Add(new ButtonText("Join".AsLoc(), onJoinClicked));
            buttons.Add(new ButtonText("Disconnect".AsLoc(), onDisconnectClicked));

            column.Add(m_statusLabel);
            column.Add(m_addressField);
            column.Add(buttons);
            column.Add(m_peersLabel);
            column.Add(m_countersLabel);

            m_window.Add(column);

            gameLoop.InputUpdate.AddNonSaveable(this, onInputUpdate);
            gameLoop.RenderUpdate.AddNonSaveable(this, onRenderUpdate);

            tryAddToolbarButton(toolbar);

            Log.Info($"CaptainParty: party window ready ({TOGGLE_KEY} also toggles it).");
        }

        /// <summary>
        /// Adds a button to the toolbar's main menu, next to the game's own window buttons.
        /// </summary>
        /// <remarks>
        /// A discoverable button is the point: a hotkey nobody is told about may as well not exist. The hotkey
        /// stays as a fallback because this call reaches into HUD internals that a game update could move, and
        /// losing the button should not mean losing all access to the panel.
        /// </remarks>
        private void tryAddToolbarButton(ToolbarHud toolbar)
        {
            if (toolbar == null)
            {
                return;
            }

            try
            {
                toolbar.AddMainMenuButton(
                    "Captain Party".AsLoc(),
                    new PartyToolbarController(Open, Close),
                    "Assets/Unity/UserInterface/Hud/HudMenu.png",
                    TOOLBAR_ORDER,
                    null);

                Log.Info("CaptainParty: added the toolbar button.");
            }
            catch (Exception ex)
            {
                Log.Warning($"CaptainParty: could not add the toolbar button ({ex.GetType().Name}: {ex.Message}). Use {TOGGLE_KEY} instead.");
            }
        }

        /// <summary>
        /// Connects the toolbar button to the panel. The toolbar activates an item when its button is pressed and
        /// deactivates it when something else takes over, which is how the panel opens and closes.
        /// </summary>
        /// <remarks>
        /// The activate-to-open mapping is inferred from the interface rather than documented, so the hotkey is
        /// kept as a fallback. <see cref="IsVisible"/> is always true because the button should always be offered;
        /// it never changes, hence the empty event.
        /// </remarks>
        private sealed class PartyToolbarController : IToolbarItemController
        {
            private readonly Action m_open;
            private readonly Action m_close;

            public PartyToolbarController(Action open, Action close)
            {
                m_open = open;
                m_close = close;
            }

            public ControllerConfig Config => ControllerConfig.Window;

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

            /// <summary>False: this panel consumes no raw input, so the game keeps handling it normally.</summary>
            public bool InputUpdate()
            {
                return false;
            }
        }

        private void onInputUpdate(GameTime time)
        {
            if (Input.GetKeyDown(TOGGLE_KEY))
            {
                Toggle();
            }
        }

        public void Toggle()
        {
            if (m_window.IsOpen)
            {
                Close();
            }
            else
            {
                Open();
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

        private void onRenderUpdate(GameTime time)
        {
            // Only worth refreshing while visible; the labels are not observable otherwise.
            if (!m_window.IsOpen)
            {
                return;
            }

            var session = m_service.Session;
            var status = $"{session.Role}: {session.StatusMessage}";

            if (status != m_lastStatusRendered)
            {
                m_lastStatusRendered = status;

                m_statusLabel.Value(status.AsLoc());
            }

            var peers = session.DescribePeers();

            m_peersLabel.Value((peers.Count == 0 ? "No peers" : string.Join("\n", peers)).AsLoc());

            m_countersLabel.Value($"turn {m_service.Turn}   sent {m_service.CommandsSent}   received {m_service.CommandsReceived}   dropped {m_service.CommandsDropped}".AsLoc());
        }

        private void onHostClicked()
        {
            m_service.StartHost(ProtocolConstants.DEFAULT_PORT);
        }

        private void onJoinClicked()
        {
            var address = m_addressField.GetText();

            if (string.IsNullOrWhiteSpace(address))
            {
                return;
            }

            m_service.StartClient(address.Trim(), ProtocolConstants.DEFAULT_PORT);
        }

        private void onDisconnectClicked()
        {
            m_service.Disconnect();
        }
    }
}
