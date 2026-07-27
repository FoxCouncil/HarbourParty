using System;
using System.Collections.Generic;
using CaptainParty.Sync;
using Mafi;
using Mafi.Core.Products;
using Mafi.Core.Prototypes;
using Mafi.Localization;
using Mafi.Collections;
using Mafi.Unity.InputControl;
using Mafi.Unity.Ui.Library;
using Mafi.Unity.UiToolkit.Component;
using Mafi.Unity.UiToolkit.Library;

namespace CaptainParty.Ui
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

        private readonly PartyService m_service;
        private readonly ProtosDb m_protosDb;
        private readonly UnlockedProtosDbForUi m_unlockedProtos;
        private readonly Column m_captainsList;

        private readonly Column m_root;
        private readonly Column m_partnerRequestsList;
        private readonly Column m_activityList;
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
        private string m_lastCaptains = "~unset~";

        public UiComponent Root => m_root;

        public TradeTabContent(PartyService service, ProtosDb protosDb, UnlockedProtosDbForUi unlockedProtos)
        {
            m_service = service;
            m_protosDb = protosDb;
            m_unlockedProtos = unlockedProtos;

            m_root = new Column(10);
            m_root.Padding(10);

            // Panels fill the window rather than shrinking to their content.
            m_root.Width(Percent.Hundred);

            m_partnerRequestsList = new Column(6);
            m_activityList = new Column(2);
            m_captainsList = new Column(4);

            m_resultLabel = new Label("".AsLoc());
            m_resultLabel.TinyFontSize();

            m_root.Add(buildNeedsSection());
            m_root.Add(sectionWith("Requests".AsLoc(), "What other captains on your network are short of. Offer them anything you can spare.".AsLoc(), m_partnerRequestsList));
            m_root.Add(sectionWith("Recent shipments".AsLoc(), "Goods sent and received in this session.".AsLoc(), m_activityList));
            m_root.Add(sectionWith("Captains on your network".AsLoc(), "Other players running Captain Party on this network. They connect automatically.".AsLoc(), m_captainsList));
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
                "Add what you need from your friends.".AsLoc(),
                new ButtonVariant(),
                false,
                false,
                false);

            panel.BodyAdd(m_needsPicker);

            return panel;
        }

        private IEnumerable<ProductProto> currentNeeds()
        {
            foreach (var entry in m_service.OurRequests)
            {
                var product = m_service.FindProduct(entry.Key);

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
                row.Add(new Icon(product, false, true));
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
                if (m_unlockedProtos == null || m_unlockedProtos.IsUnlocked(product))
                {
                    products.Add(product);
                }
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
            var signature = describePartnerSignature(partners);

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
                m_partnerRequestsList.Add(new Title(partner.CaptainName.AsLoc()));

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

                    var haveLabel = new Label($"/ {availableNow}".AsLoc());
                    haveLabel.Tooltip($"You have {availableNow} in storage.".AsLoc(), false, false, false);

                    amountField.Tooltip("How much to send. You cannot offer more than you have.".AsLoc(), false, false, false);

                    var sendTooltip = captured == null
                        ? "Unknown product.".AsLoc()
                        : $"Send {captured.Strings.Name.TranslatedString} to this captain.".AsLoc();

                    var send = new ButtonText("Send".AsLoc(), () =>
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

                        m_resultLabel.Value(m_service.SendGoods(captured, Math.Min(amount, MAX_PER_SHIPMENT)).AsLoc());
                    });

                    send.Tooltip(sendTooltip, false, false, false);

                    var action = new Row(4);
                    action.AlignItemsCenter();
                    action.Add(new Label("Offer:".AsLoc()));
                    action.Add(amountField);
                    action.Add(haveLabel);
                    action.Add(send);

                    m_partnerRequestsList.Add(productRow(product, line.ProductId, 0, null, action));
                }
            }
        }

        /// <summary>
        /// Every captain currently connected, as a card each.
        /// </summary>
        private void refreshCaptains()
        {
            var peers = m_service.Session.DescribePeers();
            var signature = string.Join("|", peers);

            if (signature == m_lastCaptains)
            {
                return;
            }

            m_lastCaptains = signature;

            m_captainsList.Clear();

            if (peers.Count == 0)
            {
                m_captainsList.Add(emptyNote("Nobody else is on your network right now."));

                return;
            }

            foreach (var peer in peers)
            {
                var card = new Row(6);
                card.AlignItemsCenter();
                card.Fill();

                var label = new Label(peer.AsLoc());
                label.FlexGrow(1, Percent.Zero);

                card.Add(label);

                m_captainsList.Add(card);
            }
        }

        private void refreshActivity()
        {
            var activity = m_service.RecentActivity;
            var signature = string.Join("|", activity);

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
                var label = new Label(entry.AsLoc());
                label.TinyFontSize();

                m_activityList.Add(label);
            }
        }

        private UiComponent emptyNote(string text)
        {
            var label = new Label(text.AsLoc());
            label.TinyFontSize();

            return label;
        }
        private string describePartnerSignature(IReadOnlyList<Protocol.RequestsMessage> partners)
        {
            var parts = new List<string>();

            foreach (var partner in partners)
            {
                foreach (var line in partner.Lines)
                {
                    parts.Add($"{partner.CaptainName}:{line.ProductId}={line.Quantity}");
                }

                if (partner.Lines.Count == 0)
                {
                    parts.Add($"{partner.CaptainName}:empty");
                }
            }

            parts.Sort(StringComparer.Ordinal);

            return string.Join("|", parts);
        }
    }
}
