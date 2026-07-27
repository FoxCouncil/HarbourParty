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

        private readonly PartyService m_service;
        private readonly ProtosDb m_protosDb;
        private readonly UnlockedProtosDbForUi m_unlockedProtos;
        private readonly Column m_captainsList;

        private readonly Column m_root;
        private readonly Label m_statusLabel;
        private readonly Column m_ourRequestsList;
        private readonly Column m_partnerRequestsList;
        private readonly Column m_activityList;
        private readonly Label m_resultLabel;
        private readonly Label m_previewLabel;
        private readonly SingleProductPickerUi m_productPicker;
        private readonly TextField m_quantityField;

        /// <summary>Whatever the picker currently has selected. None until the player chooses something.</summary>
        private Option<ProductProto> m_selectedProduct = Option<ProductProto>.None;

        /// <summary>
        /// What the lists last rendered. Rebuilding rows every frame would churn the whole UI sixty times a
        /// second, so rows are only rebuilt when the text they would show actually changes.
        /// </summary>
        /// <summary>
        /// Each starts as a value the real signature can never equal, so every list renders once when the window
        /// is first built rather than staying empty until something changes.
        /// </summary>
        private string m_lastOurRequests = "~unset~";
        private string m_lastPartnerRequests = "~unset~";
        private string m_lastActivity = "~unset~";
        private string m_lastCaptains = "~unset~";
        private string m_lastPreviewText = "~unset~";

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

            m_statusLabel = new Label("Looking for captains on your network...".AsLoc());
            m_statusLabel.TinyFontSize();

            m_ourRequestsList = new Column(4);
            m_partnerRequestsList = new Column(6);
            m_activityList = new Column(2);
            m_captainsList = new Column(4);

            // The game's own product picker: a searchable popup grid of icons, exactly as the Loans tab uses.
            // Far better than typing a name, and it can only ever produce a product that actually exists.
            m_productPicker = new SingleProductPickerUi(
                allTradeableProducts,
                product => m_selectedProduct = Option.Some(product),
                () => m_selectedProduct,
                () => m_selectedProduct = Option<ProductProto>.None,
                null,
                false,
                false);

            m_quantityField = new TextField();
            m_quantityField.Placeholder("Amount".AsLoc());
            m_quantityField.Width(90);

            m_resultLabel = new Label("".AsLoc());
            m_resultLabel.TinyFontSize();

            m_previewLabel = new Label("".AsLoc());
            m_previewLabel.TinyFontSize();

            m_root.Add(m_statusLabel);
            m_root.Add(sectionWith("You are asking for".AsLoc(), m_ourRequestsList));
            m_root.Add(sectionWith("Your friends are asking for".AsLoc(), m_partnerRequestsList));
            m_root.Add(buildComposer());
            m_root.Add(sectionWith("Recent shipments".AsLoc(), m_activityList));
            m_root.Add(sectionWith("Captains on your network".AsLoc(), m_captainsList));
        }

        /// <summary>
        /// A titled section, drawn as the game's own collapsible panel.
        /// </summary>
        /// <remarks>
        /// Content goes to <c>Body</c>, not to the panel itself - the same distinction as
        /// <see cref="Window.Body"/>. Adding straight to the panel puts children outside its frame, which is what
        /// made these look broken the first time they were tried.
        /// </remarks>
        private UiComponent sectionWith(LocStrFormatted title, UiComponent body)
        {
            var panel = new PanelWithHeader(title);
            panel.Width(Percent.Hundred);

            panel.BodyAdd(body);

            return panel;
        }

        private UiComponent buildComposer()
        {
            var panel = new PanelWithHeader("Send or request goods".AsLoc());
            panel.Width(Percent.Hundred);

            var column = new Column(6);

            var entryRow = new Row(6);
            entryRow.AlignItemsCenter();
            entryRow.Add(m_productPicker);
            entryRow.Add(m_quantityField);

            var buttonRow = new Row(6);
            buttonRow.Add(new ButtonText("Add request".AsLoc(), onRequestClicked));
            buttonRow.Add(new ButtonText("Send goods".AsLoc(), onSendClicked));

            column.Add(entryRow);
            column.Add(m_previewLabel);
            column.Add(buttonRow);
            column.Add(m_resultLabel);

            panel.BodyAdd(column);

            return panel;
        }

        /// <summary>
        /// One product line: icon, amount, name, and an optional note on the right.
        /// </summary>
        /// <remarks>
        /// Deliberately the same shape the game uses for products everywhere else, so a friend's request reads
        /// like any other list of goods rather than a line of debug text.
        /// </remarks>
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

            var nameLabel = new Label($"{quantity}  {name}".AsLoc());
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

        private ProductProto findProduct(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var wanted = text.Trim();

            foreach (var product in m_protosDb.All<ProductProto>())
            {
                if (string.Equals(product.Id.Value, wanted, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(product.Strings.Name.TranslatedString, wanted, StringComparison.OrdinalIgnoreCase))
                {
                    return product;
                }
            }

            return null;
        }

        private bool readInputs(out ProductProto product, out int quantity)
        {
            product = m_selectedProduct.ValueOrNull;
            quantity = 0;

            if (product == null)
            {
                m_resultLabel.Value("Pick a product first.".AsLoc());

                return false;
            }

            if (!int.TryParse(m_quantityField.GetText(), out quantity) || quantity <= 0)
            {
                m_resultLabel.Value("Enter an amount.".AsLoc());

                return false;
            }

            if (quantity > MAX_PER_SHIPMENT)
            {
                quantity = MAX_PER_SHIPMENT;
            }

            return true;
        }

        private void onRequestClicked()
        {
            if (!readInputs(out var product, out var quantity))
            {
                return;
            }

            m_service.SetRequest(product, quantity);

            m_resultLabel.Value($"Asking friends for {quantity} {product.Strings.Name}.".AsLoc());
        }

        private void onSendClicked()
        {
            if (!readInputs(out var product, out var quantity))
            {
                return;
            }

            m_resultLabel.Value(m_service.SendGoods(product, quantity).AsLoc());
        }

        public void Refresh()
        {
            m_statusLabel.Value(m_service.Session.StatusMessage.AsLoc());

            refreshPreview();
            refreshOurRequests();
            refreshPartnerRequests();
            refreshActivity();
            refreshCaptains();
        }

        /// <summary>
        /// Mirrors what the typed text resolves to, as it is typed.
        /// </summary>
        /// <remarks>
        /// Typing a product name is guesswork without this: the player finds out they got it wrong only after
        /// clicking. Showing the matched icon, the real name and the amount in stock turns the field into
        /// something that confirms itself, and answers "can I even send this" before the click.
        /// </remarks>
        private void refreshPreview()
        {
            var product = m_selectedProduct.ValueOrNull;
            var text = product?.Id.Value ?? "";

            if (text == m_lastPreviewText)
            {
                return;
            }

            m_lastPreviewText = text;

            m_previewLabel.Value(product == null
                ? "".AsLoc()
                : $"You have {m_service.Goods.CountAvailable(product)} {product.Strings.Name.TranslatedString}".AsLoc());
        }

        private void refreshOurRequests()
        {
            var requests = m_service.OurRequests;
            var signature = describeSignature(requests);

            if (signature == m_lastOurRequests)
            {
                return;
            }

            m_lastOurRequests = signature;

            m_ourRequestsList.Clear();

            if (requests.Count == 0)
            {
                m_ourRequestsList.Add(emptyNote("Nothing yet. Add what you need below."));

                return;
            }

            foreach (var entry in requests)
            {
                var product = m_service.FindProduct(entry.Key);
                var productId = entry.Key;

                var remove = new ButtonText("Remove".AsLoc(), () =>
                {
                    if (product != null)
                    {
                        m_service.SetRequest(product, 0);
                    }
                });

                m_ourRequestsList.Add(productRow(product, productId, entry.Value, null, remove));
            }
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
                    var wanted = line.Quantity;

                    // Sends the smaller of what they asked for and what we actually have, so the button is
                    // always safe to press and never promises goods that are not there.
                    var sendable = Math.Min(wanted, have);

                    UiComponent action = null;

                    if (product != null && sendable > 0)
                    {
                        action = new ButtonText($"Send {sendable}".AsLoc(), () =>
                        {
                            m_resultLabel.Value(m_service.SendGoods(product, sendable).AsLoc());
                        });
                    }

                    m_partnerRequestsList.Add(productRow(product, line.ProductId, wanted, $"you have {have}", action));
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

        private string describeSignature(IReadOnlyDictionary<string, int> requests)
        {
            var parts = new List<string>();

            foreach (var entry in requests)
            {
                parts.Add($"{entry.Key}={entry.Value}");
            }

            parts.Sort(StringComparer.Ordinal);

            return string.Join("|", parts);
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
