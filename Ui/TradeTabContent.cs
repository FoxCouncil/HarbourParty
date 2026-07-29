// Harbour Party - a Captain of Industry mod.
// Copyright (c) 2023-2026 Fox. Licensed under COI-Open 1.0; see LICENSE.
// https://www.captain-of-industry.com/modding-policy

using System;
using System.Collections.Generic;
using HarbourParty.Protocol;
using HarbourParty.Sync;
using Mafi;
using Mafi.Core.Products;
using Mafi.Core.Prototypes;
using Mafi.Localization;
using Mafi.Collections;
using Mafi.Unity.InputControl;
using Mafi.Unity.Ui.Library;
using Mafi.Unity.UiToolkit.Component;
using Mafi.Unity.UiToolkit.Library;

namespace HarbourParty.Ui
{
    /// <summary>
    /// Contents of the Trade with Friends window: a want list, the partners' want lists, and a way to ship goods.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Built from the game's own library pieces - <see cref="PanelWithHeader"/> sections, <see cref="PanelRow"/>
    /// rows, and real product <see cref="Icon"/>s - so it reads as part of Captain of Industry rather than a mod
    /// bolted on. Product lines look like the game's own product lines because they are made of the same parts.
    /// </para>
    /// <para>
    /// Useful alone: requests can be written with nobody else on the network, and are published the moment
    /// someone appears.
    /// </para>
    /// </remarks>
    public sealed class TradeTabContent
    {
        /// <summary>Caps a single shipment. Stops a slip of the keyboard emptying a base in one click.</summary>
        private const int MAX_PER_SHIPMENT = 10000;

        /// <summary>Starting amount in an offer box, matching the loan UI this row is modelled on.</summary>
        private const int DEFAULT_OFFER = 100;

        /// <summary>Captain card border states: idle, hovered, and the one currently chosen.</summary>
        private static readonly ColorRgba IDLE_BORDER = ColorRgba.DarkGray;
        private static readonly ColorRgba HOVER_BORDER = ColorRgba.LightGray;
        private static readonly ColorRgba SELECTED_BORDER = ColorRgba.Gold;

        private readonly PartyService m_service;
        private readonly ProtosDb m_protosDb;
        private readonly UnlockedProtosDbForUi m_unlockedProtos;
        private readonly Column m_captainsList;

        private readonly Column m_root;
        private readonly Column m_partnerRequestsList;
        private readonly Column m_activityList;
        private readonly ScrollColumn m_activityScroller;
        private readonly Label m_resultLabel;
        private MultipleProductsPickerUi m_needsPicker;



        /// <summary>
        /// What the lists last rendered. Rebuilding rows every frame would churn the whole UI sixty times a
        /// second, so rows are only rebuilt when the text they would show actually changes.
        /// </summary>
        /// <summary>
        /// Each starts as a value the real signature can never equal, so every list renders once when the window
        /// is first built rather than staying empty until something changes.
        /// </summary>
        private string m_lastPartnerRequests = "~unset~";
        private string m_lastActivity = "~unset~";

        /// <summary>Width of a four digit readout, and of the same readout at <c>Large()</c>.</summary>
        /// <remarks>
        /// Fixed pixels because the box has to be one width whatever it currently shows. Starting figures - if a
        /// four digit value crowds the edges or leaves a gap, these are the two numbers to move.
        /// </remarks>
        private const int DIGITS_4_PX = 44;

        private const int DIGITS_4_LARGE_PX = 54;
        private string m_lastCaptains = "~unset~";

        /// <summary>Guid of the captain whose requests are on show. Null only when nobody is connected.</summary>
        private string m_selectedCaptainGuid;

        public UiComponent Root => m_root;

        public TradeTabContent(PartyService service, ProtosDb protosDb, UnlockedProtosDbForUi unlockedProtos)
        {
            m_service = service;
            m_protosDb = protosDb;
            m_unlockedProtos = unlockedProtos;

            // 2px matches the game's own window-to-section spacing.
            m_root = new Column(1);
            m_root.Padding(2);

            // Panels fill the window rather than shrinking to their content.
            m_root.Width(Percent.Hundred);

            m_partnerRequestsList = new Column(2);
            m_activityList = new Column(1);

            // Fixed height with its own scroller: the log is a running list, so letting it grow would push the
            // panels above it around every time a trade happened.
            m_activityScroller = new ScrollColumn();
            m_activityScroller.Height(84.px());
            m_activityScroller.Width(Percent.Hundred);
            m_activityScroller.Add(m_activityList);
            m_captainsList = new Column(2);

            m_resultLabel = new Label("".AsLoc());
            m_resultLabel.TinyFontSize();

            m_root.Add(buildNeedsSection());
            m_root.Add(sectionWith("Requests".AsLoc(), "What other captains on your network are short of. Offer them anything you can spare.".AsLoc(), m_partnerRequestsList));
            m_root.Add(sectionWith("Captains Online".AsLoc(), "Other players running Harbour Party on this network. They connect automatically. Select one to see what they need.".AsLoc(), m_captainsList));
            // The log is deliberately per-session, so the only housekeeping it needs is a way to empty it.
            var activityBody = new Column(2);
            activityBody.Width(Percent.Hundred);
            activityBody.Add(m_activityScroller);

            var clearRow = new Row(0);
            clearRow.Width(Percent.Hundred);

            // A spacer that swallows the free width, pushing the button to the right edge. FlexGrow rather than a
            // justify-content helper because FlexGrow is the idiom already working elsewhere in this file.
            var clearSpacer = new Column(0);
            clearSpacer.FlexGrow(1, Percent.Zero);

            clearRow.Add(clearSpacer);
            clearRow.Add(new ButtonText(Button.General, "Clear".AsLoc(), () => m_service.ClearActivity()));

            activityBody.Add(clearRow);

            m_root.Add(sectionWith("Trade Log".AsLoc(), "Goods sent and received in this session.".AsLoc(), activityBody));
        }

        /// <summary>
        /// A titled section, drawn as the game's own collapsible panel.
        /// </summary>
        /// <remarks>
        /// Content goes to <c>Body</c>, not to the panel itself - the same distinction as
        /// <see cref="Window.Body"/>. Adding straight to the panel puts children outside its frame, which is what
        /// made these look broken the first time they were tried.
        /// </remarks>
        private UiComponent sectionWith(LocStrFormatted title, LocStrFormatted tooltip, UiComponent body)
        {
            var panel = new PanelWithHeader(title);
            panel.Width(Percent.Hundred);
            panel.TitleTooltip(tooltip);

            panel.BodyAdd(body);

            return panel;
        }

        /// <summary>
        /// The needs strip: a plus button followed by an icon per need, each removable on hover.
        /// </summary>
        /// <remarks>
        /// This is the same control the game uses for "what can be dumped by trucks" - a compact row of product
        /// icons rather than a list of text rows, which is the right shape for a short set of products with no
        /// quantities attached.
        /// </remarks>
        private UiComponent buildNeedsSection()
        {
            var panel = new PanelWithHeader("Needs".AsLoc());
            panel.Width(Percent.Hundred);
            panel.TitleTooltip("Products you want from your friends. They see this list and can send you some.".AsLoc());

            m_needsPicker = new MultipleProductsPickerUi(
                allTradeableProducts,
                currentNeeds,
                product => m_service.AddNeed(product),
                product => m_service.RemoveNeed(product.Id.Value),
                "".AsLoc(),
                Button.General,
                true,
                false,
                true);

            panel.BodyAdd(m_needsPicker);

            return panel;
        }

        private IEnumerable<ProductProto> currentNeeds()
        {
            foreach (var productId in m_service.OurRequests)
            {
                var product = m_service.FindProduct(productId);

                if (product != null)
                {
                    yield return product;
                }
            }
        }

        private UiComponent productRow(ProductProto product, string productId, int quantity, string note, UiComponent action)
        {
            var row = new Row(6);
            row.AlignItemsCenter();
            row.Fill();

            if (product != null)
            {
                // Without an explicit size the icon collapses to nothing and the row reads as bare text.
                var icon = new Icon(product, false, true);
                icon.Size(24.px());

                row.Add(icon);
            }

            var name = product?.Strings.Name.TranslatedString ?? productId;

            var nameLabel = new Label((quantity > 0 ? $"{quantity}  {name}" : name).AsLoc());
            nameLabel.FlexGrow(1, Percent.Zero);

            row.Add(nameLabel);

            if (!string.IsNullOrEmpty(note))
            {
                // Pushed to the far edge by the label above growing into the gap, which is how the game's own
                // rows put a value on the right.
                var noteLabel = new Label(note.AsLoc());
                noteLabel.TinyFontSize();

                row.Add(noteLabel);
            }

            if (action != null)
            {
                row.Add(action);
            }

            return row;
        }

        /// <summary>
        /// What the picker offers: only products this captain has actually unlocked.
        /// </summary>
        /// <remarks>
        /// Offering the full prototype list meant scrolling past hundreds of things the player has never seen and
        /// cannot produce. The unlocked set is the same one the game's own product pickers use.
        /// </remarks>
        private Lyst<ProductProto> allTradeableProducts()
        {
            var products = new Lyst<ProductProto>();

            foreach (var product in m_protosDb.All<ProductProto>())
            {
                if (m_unlockedProtos != null && !m_unlockedProtos.IsUnlocked(product))
                {
                    continue;
                }

                // Virtual products - electricity, heat, space research points - have no physical form to load
                // onto a ship, so offering them here would be offering something that can never arrive.
                if (product is VirtualProductProto)
                {
                    continue;
                }

                // Molten metal and exhaust gases cannot be traded: there is nothing to hold them. Goods move
                // through storages and the trading dock, and neither will take a product the game itself marks
                // as not storable, so listing one would let a captain ask for something that can never arrive.
                if (!product.IsStorable)
                {
                    continue;
                }

                products.Add(product);
            }

            return products;
        }
        public void Refresh()
        {
            refreshPartnerRequests();
            refreshActivity();
            refreshCaptains();
        }
        private void refreshPartnerRequests()
        {
            var partners = m_service.PartnerRequests;
            // Whole seconds of remaining cooldown are part of the fingerprint, so the Send button redraws once
            // per second while restocking and then stops. Without this the countdown froze at whatever it showed
            // when the row was built.
            var signature = describePartnerSignature(partners) + "/" + m_selectedCaptainGuid;

            if (signature == m_lastPartnerRequests)
            {
                return;
            }

            m_lastPartnerRequests = signature;

            m_partnerRequestsList.Clear();

            if (partners.Count == 0)
            {
                m_partnerRequestsList.Add(emptyNote("No friends found yet. They appear here automatically."));

                return;
            }

            foreach (var partner in partners)
            {
                // One captain at a time, chosen in the Captains Online strip. Matched on guid so two friends
                // sharing a Steam name stay separate.
                if (m_selectedCaptainGuid != null && partner.PeerGuid != m_selectedCaptainGuid)
                {
                    continue;
                }

                m_partnerRequestsList.Add(new Title(shorten(partner.CaptainName, 22).AsLoc()));

                if (partner.Lines.Count == 0)
                {
                    m_partnerRequestsList.Add(emptyNote("Not asking for anything."));

                    continue;
                }

                foreach (var line in partner.Lines)
                {
                    var product = m_service.FindProduct(line.ProductId);

                    // Showing what we hold makes the list actionable: the player can see at a glance whether
                    // they can actually help.
                    var have = product != null ? m_service.Goods.CountAvailable(product) : 0;
                    // Laid out like the game's loan row: amount to give, the total we hold beside it, then the
                    // action. Starts at 100 so the common case is one click, and is clamped to what we have.
                    var captured = product;
                    var availableNow = have;

                    var amountField = new TextField();
                    amountField.Width(70);
                    amountField.Text(Math.Min(DEFAULT_OFFER, Math.Max(availableNow, 0)).ToString());

                    // The game's seven-segment readout, as used for loan amounts and stat panels.
                    var haveDisplay = new Display();

                    // Pinned to four digits at both ends so the box is one fixed size. MinDigits alone did not
                    // hold it: the readout still narrowed on a two digit value, and a column that changes width
                    // with its contents throws the whole strip out of line.
                    haveDisplay.MinDigits(4);
                    haveDisplay.MinWidth(DIGITS_4_LARGE_PX.px());
                    haveDisplay.MaxWidth(DIGITS_4_LARGE_PX.px());
                    haveDisplay.Large();
                    haveDisplay.SetValue(availableNow.ToString().AsLoc());
                    haveDisplay.Tooltip($"You can send {availableNow}.".AsLoc(), false, false, false);

                    amountField.Tooltip("How much to send. You cannot offer more than you have.".AsLoc(), false, false, false);

                    var sendTooltip = captured == null
                        ? "Unknown product.".AsLoc()
                        : $"Send {captured.Strings.Name.TranslatedString} to this captain.".AsLoc();

                    var send = new ButtonText(Button.Primary, "Send".AsLoc(), () =>
                    {
                        if (captured == null)
                        {
                            return;
                        }

                        if (!int.TryParse(amountField.GetText(), out var amount) || amount <= 0)
                        {
                            m_resultLabel.Value("Enter an amount to send.".AsLoc());

                            return;
                        }

                        if (amount > availableNow)
                        {
                            m_resultLabel.Value($"You only have {availableNow} to give.".AsLoc());

                            return;
                        }

                        m_resultLabel.Value(m_service.SendGoods(m_selectedCaptainGuid, captured, Math.Min(amount, MAX_PER_SHIPMENT)).AsLoc());
                    });

                    send.Tooltip(sendTooltip, false, false, false);

                    var action = new Row(4);
                    action.AlignItemsCenter();
                    action.Add(new Label("Offer:".AsLoc()));
                    action.Add(amountField);
                    action.Add(haveDisplay);
                    action.Add(send);

                    m_partnerRequestsList.Add(productRow(product, line.ProductId, 0, null, action));
                }
            }
        }

        /// <summary>
        /// One profile card per connected captain, acting as a radio group.
        /// </summary>
        /// <remarks>
        /// Selecting a captain filters the Requests section to just them, so with several friends online the list
        /// stays about one person at a time. The first captain is selected automatically, including when they
        /// arrive later, so the panel is never showing nothing while somebody is available.
        /// </remarks>
        private void refreshCaptains()
        {
            var captains = m_service.Session.Captains;
            var parts = new List<string>();

            foreach (var captain in captains)
            {
                parts.Add(captain.PeerGuid + ":" + captain.Name);
            }

            var signature = string.Join("|", parts) + "/" + m_selectedCaptainGuid;

            if (signature == m_lastCaptains)
            {
                return;
            }

            m_lastCaptains = signature;

            m_captainsList.Clear();

            if (captains.Count == 0)
            {
                m_selectedCaptainGuid = null;
                m_captainsList.Add(emptyNote("Nobody else is on your network right now."));

                return;
            }

            // Auto-select, and re-select if whoever was chosen has gone.
            if (m_selectedCaptainGuid == null || indexOfGuid(captains, m_selectedCaptainGuid) < 0)
            {
                m_selectedCaptainGuid = captains[0].PeerGuid;
            }

            // RadioGroup owns the mutual exclusion and the selected visual; it is documented as not being a
            // container, so the cards are laid out here and each card's radio is registered in order.
            var group = new RadioGroup();
            var row = new Row(8);
            var selectedIndex = 0;

            for (var i = 0; i < captains.Count; ++i)
            {
                var captain = captains[i];
                var index = i;

                if (captain.PeerGuid == m_selectedCaptainGuid)
                {
                    selectedIndex = i;
                }

                row.Add(captainCard(captain, group, () => selectCaptain(index)));
            }

            group.OnChanged(index => selectCaptain(index));

            m_captainsList.Add(row);

            // notify: false - this is restoring the existing selection, not the player making a choice.
            group.Select(selectedIndex, false);
        }

        private void selectCaptain(int index)
        {
            var captains = m_service.Session.Captains;

            if (index >= 0 && index < captains.Count)
            {
                m_selectedCaptainGuid = captains[index].PeerGuid;
            }
        }

        private static int indexOfGuid(IReadOnlyList<CaptainInfo> captains, string wanted)
        {
            for (var i = 0; i < captains.Count; ++i)
            {
                if (captains[i].PeerGuid == wanted)
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>
        /// A captain as a clickable profile card: portrait, rule, name, and the group's radio mark.
        /// </summary>
        /// <remarks>
        /// The card uses <c>Button.Area</c>, documented as "bare of styling, but has hover and selected effects -
        /// suitable for lists / menus", so hover and selection are the game's own rather than drawn by hand. The
        /// radio inside it is what <see cref="RadioGroup"/> drives, keeping one captain chosen at a time.
        /// </remarks>
        private UiComponent captainCard(CaptainInfo captain, RadioGroup group, Action onPicked)
        {
            var name = captain.Name;

            var hat = new Icon("Assets/Unity/UserInterface/MainMenu/NewGame/Hat_Captain.png");
            hat.Size(44.px());

            // A one-pixel full-width rule between portrait and name.
            var divider = new Panel(true);
            divider.Width(Percent.Hundred);
            divider.Height(1.px());

            var label = new Label(shorten(name, 12).AsLoc());
            label.TinyFontSize();
            label.Tooltip(name.AsLoc(), false, false, false);

            var radio = new Radio();
            radio.OnSelected(onPicked);

            group.Add(radio);

            var inner = new Column(6);
            inner.AlignItemsCenter();
            inner.Width(Percent.Hundred);
            inner.Add(hat);
            inner.Add(divider);
            inner.Add(label);
            inner.Add(radio);

            var isSelected = captain.PeerGuid == m_selectedCaptainGuid;

            var card = new Button(Button.Area, onPicked);
            card.Width(104.px());
            card.Padding(8.px());
            card.Add(inner);
            card.Tooltip($"Show what {name} needs.".AsLoc(), false, false, false);

            // Three explicit states. Button.Area carries hover and selected effects of its own, but they are
            // subtle on a large card, so the border makes the current choice unmissable.
            card.Border(2.px(), isSelected ? SELECTED_BORDER : IDLE_BORDER, null);

            card.OnMouseEnterLeave(
                () => card.BorderColor(isSelected ? SELECTED_BORDER : HOVER_BORDER),
                () => card.BorderColor(isSelected ? SELECTED_BORDER : IDLE_BORDER));

            return card;
        }

        private void refreshActivity()
        {
            var activity = m_service.RecentActivity;
            var parts = new List<string>();

            foreach (var entry in activity)
            {
                parts.Add($"{entry.Product?.Id.Value}:{entry.Delta}:{entry.Other}");
            }

            var signature = string.Join("|", parts);

            if (signature == m_lastActivity)
            {
                return;
            }

            m_lastActivity = signature;

            m_activityList.Clear();

            if (activity.Count == 0)
            {
                m_activityList.Add(emptyNote("Nothing traded yet."));

                return;
            }

            foreach (var entry in activity)
            {
                m_activityList.Add(ledgerRow(entry));
            }
        }

        /// <summary>
        /// One ledger line: icon, signed amount, and who it moved between.
        /// </summary>
        /// <remarks>
        /// Coloured like an account statement - green in, red out - so direction reads at a glance without
        /// parsing the words.
        /// </remarks>
        private UiComponent ledgerRow(TradeLogEntry entry)
        {
            var row = new Row(6);
            row.AlignItemsCenter();
            row.Fill();

            if (entry.Product != null)
            {
                var icon = new Icon(entry.Product, false, true);
                icon.Size(18.px());

                row.Add(icon);
            }

            var incoming = entry.Delta > 0;

            if (entry.Product == null)
            {
                var refused = new Label($"refused from {entry.Other}".AsLoc());
                refused.TinyFontSize();
                refused.Color(ColorRgba.Gray);

                row.Add(refused);

                return row;
            }

            // The figure in the game's seven-segment readout, coloured by direction. Only the number is
            // coloured; the words around it stay neutral so the line does not shout.
            var amount = new Display();

            // Four digits wide, fixed at both ends. MinDigits is not enough on its own here: this readout is
            // given a string rather than a number, so the digit reservation never applies to it at all, and the
            // box collapsed onto whatever text it held. Pinning min and max is what keeps the ledger in column.
            amount.MinDigits(4);
            amount.MinWidth(DIGITS_4_PX.px());
            amount.MaxWidth(DIGITS_4_PX.px());
            amount.SetValue($"{(incoming ? "+" : "-")}{Math.Abs(entry.Delta)}".AsLoc());
            amount.TextColor(incoming ? ColorRgba.Green : ColorRgba.Red);

            row.Add(amount);

            // Fixed width so "from" and "to" occupy the same column and the names line up down the log.
            var direction = new Label((incoming ? "from" : "to").AsLoc());
            direction.TinyFontSize();
            direction.Width(34.px());

            row.Add(direction);

            // A read-only field rather than a label: it gives the name the same inset box the game uses for
            // values, and stays selectable without being editable.
            var who = new TextField();
            who.Text(shorten(entry.Other, 18));
            who.Readonly(true);
            who.FlexGrow(1, Percent.Zero);

            row.Add(who);

            return row;
        }

        /// <summary>
        /// Shortens a captain's name to fit the space it is given.
        /// </summary>
        /// <remarks>
        /// Steam personas can be far longer than the card or ledger row allows, and an over-long one pushed the
        /// layout around. Cut with an ellipsis rather than wrapping, so every row keeps the same height.
        /// </remarks>
        private static string shorten(string name, int maxChars)
        {
            if (string.IsNullOrEmpty(name) || name.Length <= maxChars)
            {
                return name ?? string.Empty;
            }

            return name.Substring(0, Math.Max(maxChars - 1, 1)).TrimEnd() + "…";
        }

        private UiComponent emptyNote(string text)
        {
            var label = new Label(text.AsLoc());
            label.TinyFontSize();

            return label;
        }
        /// <summary>
        /// A fingerprint of everything the request rows display.
        /// </summary>
        /// <remarks>
        /// Includes how much of each product we currently hold. Without that the rows only redrew when a partner
        /// changed their list, so the stock readout sat at whatever it was when the row was built and never moved
        /// while the base kept producing.
        /// </remarks>
        private string describePartnerSignature(IReadOnlyList<PartnerRequests> partners)
        {
            var parts = new List<string>();

            foreach (var partner in partners)
            {
                foreach (var line in partner.Lines)
                {
                    var product = m_service.FindProduct(line.ProductId);
                    var have = product != null ? m_service.Goods.CountAvailable(product) : 0;

                    parts.Add($"{partner.PeerGuid}:{line.ProductId}@{have}");
                }

                if (partner.Lines.Count == 0)
                {
                    parts.Add($"{partner.PeerGuid}:empty");
                }
            }

            parts.Sort(StringComparer.Ordinal);

            return string.Join("|", parts);
        }
    }
}
