using System.Collections.Generic;
using CaptainParty.Sync;
using Mafi.Core.Products;
using Mafi.Core.Prototypes;
using Mafi.Localization;
using Mafi.Unity.UiToolkit.Component;
using Mafi.Unity.UiToolkit.Library;

namespace CaptainParty.Ui
{
    /// <summary>
    /// The contents of the Captain Party tab: a want list, the partners' want lists, and a way to ship goods.
    /// </summary>
    /// <remarks>
    /// Built so it is useful alone: a captain can fill in what they want with nobody else on the network, and the
    /// list is published the moment someone appears. Waiting for a partner before letting requests be written
    /// would make the tab pointless most of the time.
    /// </remarks>
    public sealed class TradeTabContent
    {
        /// <summary>Caps a single shipment. Stops a slip of the keyboard emptying a base in one click.</summary>
        private const int MAX_PER_SHIPMENT = 10000;

        private readonly PartyService m_service;
        private readonly ProtosDb m_protosDb;

        private readonly Column m_root;
        private readonly Label m_statusLabel;
        private readonly Label m_ourRequestsLabel;
        private readonly Label m_partnerRequestsLabel;
        private readonly Label m_activityLabel;
        private TextField m_productField;
        private TextField m_quantityField;
        private readonly Label m_resultLabel;

        public UiComponent Root => m_root;

        public TradeTabContent(PartyService service, ProtosDb protosDb)
        {
            m_service = service;
            m_protosDb = protosDb;

            m_root = new Column(12);
            m_root.Padding(12);

            m_statusLabel = new Label("Looking for captains...".AsLoc());
            m_ourRequestsLabel = new Label("Nothing requested yet.".AsLoc());
            m_partnerRequestsLabel = new Label("No partners connected.".AsLoc());
            m_activityLabel = new Label("".AsLoc());
            m_resultLabel = new Label("".AsLoc());

            m_root.Add(m_statusLabel);

            // Each section is a panel so the window reads as three distinct areas rather than one run-on column
            // of unstyled text.
            m_root.Add(section("What you want", m_ourRequestsLabel));
            m_root.Add(section("What your friends want", m_partnerRequestsLabel));
            m_root.Add(buildComposer());
            m_root.Add(section("Recent activity", m_activityLabel));
        }

        private UiComponent section(string title, UiComponent body)
        {
            var panel = new Panel(false);
            panel.Padding(10);

            var column = new Column(6);
            column.Add(new Title(title.AsLoc()));
            column.Add(body);

            panel.Add(column);

            return panel;
        }

        /// <summary>
        /// The product/amount entry and its two actions.
        /// </summary>
        /// <remarks>
        /// The fields are given explicit widths: without one a TextField stretches to fill whatever it is inside,
        /// which in a floating window means running off the edge of the screen.
        /// </remarks>
        private UiComponent buildComposer()
        {
            var panel = new Panel(false);
            panel.Padding(10);

            var column = new Column(6);
            column.Add(new Title("Send or request".AsLoc()));

            m_productField = new TextField();
            m_productField.Placeholder("product, e.g. Wood".AsLoc());
            m_productField.Width(220);

            m_quantityField = new TextField();
            m_quantityField.Placeholder("amount".AsLoc());
            m_quantityField.Width(90);

            var entryRow = new Row(8);
            entryRow.Add(m_productField);
            entryRow.Add(m_quantityField);

            var buttonRow = new Row(8);
            buttonRow.Add(new ButtonText("Request".AsLoc(), onRequestClicked));
            buttonRow.Add(new ButtonText("Send".AsLoc(), onSendClicked));

            column.Add(entryRow);
            column.Add(buttonRow);
            column.Add(m_resultLabel);

            panel.Add(column);

            return panel;
        }

        /// <summary>
        /// Resolves what the player typed to a product.
        /// </summary>
        /// <remarks>
        /// Matches the display name as well as the prototype id, because the id is an internal string a player has
        /// no reason to know. Case-insensitive for the same reason.
        /// </remarks>
        private ProductProto findProduct(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var wanted = text.Trim();

            foreach (var product in m_protosDb.All<ProductProto>())
            {
                if (string.Equals(product.Id.Value, wanted, System.StringComparison.OrdinalIgnoreCase)
                    || string.Equals(product.Strings.Name.TranslatedString, wanted, System.StringComparison.OrdinalIgnoreCase))
                {
                    return product;
                }
            }

            return null;
        }

        private bool readInputs(out ProductProto product, out int quantity)
        {
            product = findProduct(m_productField.GetText());
            quantity = 0;

            if (product == null)
            {
                m_resultLabel.Value($"No product called '{m_productField.GetText()}'.".AsLoc());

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

                m_resultLabel.Value($"Capped at {MAX_PER_SHIPMENT}.".AsLoc());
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

            m_resultLabel.Value($"Asking for {quantity} {product.Strings.Name}.".AsLoc());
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

            m_ourRequestsLabel.Value(describeOurRequests().AsLoc());
            m_partnerRequestsLabel.Value(describePartnerRequests().AsLoc());

            var activity = m_service.RecentActivity;

            m_activityLabel.Value((activity.Count == 0 ? "" : string.Join("\n", activity)).AsLoc());
        }

        private string describeOurRequests()
        {
            var requests = m_service.OurRequests;

            if (requests.Count == 0)
            {
                return "Nothing requested yet.";
            }

            var lines = new List<string>();

            foreach (var entry in requests)
            {
                var product = m_service.FindProduct(entry.Key);

                lines.Add($"  {entry.Value} x {product?.Strings.Name.TranslatedString ?? entry.Key}");
            }

            return string.Join("\n", lines);
        }

        private string describePartnerRequests()
        {
            var partners = m_service.PartnerRequests;

            if (partners.Count == 0)
            {
                return "No partners connected.";
            }

            var lines = new List<string>();

            foreach (var partner in partners)
            {
                lines.Add($"{partner.CaptainName} wants:");

                if (partner.Lines.Count == 0)
                {
                    lines.Add("  (nothing)");

                    continue;
                }

                foreach (var line in partner.Lines)
                {
                    var product = m_service.FindProduct(line.ProductId);
                    var name = product?.Strings.Name.TranslatedString ?? line.ProductId;

                    // Showing what we hold turns the list into something actionable rather than a wish nobody
                    // can judge: the player can see at a glance whether they can help.
                    var have = product != null ? m_service.Goods.CountAvailable(product) : 0;

                    lines.Add($"  {line.Quantity} x {name}   (you have {have})");
                }
            }

            return string.Join("\n", lines);
        }
    }
}
