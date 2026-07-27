using System;
using System.Collections.Generic;
using CaptainParty.Protocol;
using Mafi;
using Mafi.Core;
using Mafi.Core.GameLoop;
using Mafi.Core.Products;
using Mafi.Core.Prototypes;

namespace CaptainParty.Sync
{
    /// <summary>Goods that have left this world but not yet reached the other.</summary>
    public sealed class Shipment
    {
        public ProductProto Product;
        public int Quantity;
        public string ToCaptain;
        public DateTime SentUtc;
        public DateTime ArrivesUtc;

        public TimeSpan Remaining => ArrivesUtc - DateTime.UtcNow;

        /// <summary>How far along the voyage is, 0 to 1, for a progress bar.</summary>
        public float Progress
        {
            get
            {
                var total = (ArrivesUtc - SentUtc).TotalSeconds;

                return total <= 0 ? 1f : (float)Math.Min(1.0, Math.Max(0.0, 1.0 - Remaining.TotalSeconds / total));
            }
        }
    }

    /// <summary>One line of the trade ledger.</summary>
    public sealed class TradeLogEntry
    {
        public ProductProto Product;

        /// <summary>Negative when goods left here, positive when they arrived.</summary>
        public int Delta;

        public string Other;
    }

    /// <summary>
    /// Finds other captains on the network and moves goods between them.
    /// </summary>
    /// <remarks>
    /// Each captain plays their own world; nothing about the two simulations has to match beyond agreeing on what
    /// a product is. That is why shipments carry a prototype id and a quantity rather than game commands: no
    /// determinism to preserve, no turn barrier, and a mismatch is a refused shipment instead of a corrupted save.
    /// </remarks>
    public sealed class PartyService
    {
        /// <summary>Frames between network polls. Trading is not latency-critical, so this is deliberately lazy.</summary>
        private const int FRAMES_PER_POLL = 12;

        /// <summary>How many ledger lines to keep. The log panel is a fixed height, so older lines just scroll.</summary>
        private const int MAX_LOG_ENTRIES = 30;

        /// <summary>
        /// How long goods spend at sea.
        /// </summary>
        /// <remarks>
        /// Trading between worlds sidesteps the logistics that make production interesting, so a shipment costs
        /// time rather than being instant. Scaled by amount: a five-unit favour arrives quickly, a warehouse
        /// takes a voyage. Unlike a cooldown this never blocks the next send, so helping a friend twice in a
        /// row is fine - the cost is that the goods are gone from your side while they are in transit.
        /// </remarks>
        private static readonly TimeSpan BASE_TRANSIT = TimeSpan.FromSeconds(20);

        private static readonly TimeSpan TRANSIT_PER_UNIT = TimeSpan.FromMilliseconds(30);

        /// <summary>
        /// Ceiling on a voyage, however large the load.
        /// </summary>
        /// <remarks>
        /// Kept short on purpose. This is help between friends, not a freight contract - somebody who is stuck
        /// wants the crate now, and a long wait would make asking feel like an imposition. Two minutes is enough
        /// for a big shipment to cost something without the favour arriving too late to matter.
        /// </remarks>
        private static readonly TimeSpan MAX_TRANSIT = TimeSpan.FromMinutes(2);

        /// <summary>Shipments that have left but not yet arrived.</summary>
        private readonly List<Shipment> m_inTransit = new List<Shipment>();

        private readonly PartySession m_session = new PartySession();
        private readonly LanDiscovery m_discovery = new LanDiscovery();
        private readonly ProtosDb m_protosDb;
        private readonly List<TradeLogEntry> m_log = new List<TradeLogEntry>();

        private int m_frameCounter;
        private int m_nextOfferId = 1;

        public PartySession Session => m_session;

        public LanDiscovery Discovery => m_discovery;

        public string GameVersion { get; }

        public string ModSetFingerprint { get; }

        /// <summary>Most recent trade activity, newest first, for showing in the trade tab.</summary>
        public IReadOnlyList<TradeLogEntry> RecentActivity => m_log;

        /// <summary>What this captain is asking partners for, keyed by product id.</summary>
        private readonly Dictionary<string, int> m_ourRequests = new Dictionary<string, int>();

        public WorldGoods Goods { get; }

        public PartyService(ProtosDb protosDb, WorldGoods goods, IGameLoopEvents gameLoop, string gameVersion, string modSetFingerprint)
        {
            m_protosDb = protosDb;
            Goods = goods;

            GameVersion = gameVersion;
            ModSetFingerprint = modSetFingerprint;

            m_session.GameVersion = gameVersion;
            m_session.ModSetFingerprint = modSetFingerprint;

            m_discovery.GameVersion = gameVersion;
            m_discovery.ModSetFingerprint = modSetFingerprint;
            var captainName = resolveCaptainName();

            m_session.LocalPeerName = captainName;
            m_discovery.LocalPeerName = captainName;

            gameLoop.InputUpdate.AddNonSaveable(this, onInputUpdate);

            Start();
        }

        /// <summary>
        /// The name other captains see.
        /// </summary>
        /// <remarks>
        /// Steam persona name when Steam is up, since that is the name a player already recognises their friends
        /// by. Falls back to the machine name so the mod still works for a non-Steam or offline launch rather
        /// than showing a blank card.
        /// </remarks>
        private static string resolveCaptainName()
        {
            try
            {
                if (Steamworks.SteamClient.IsValid && Steamworks.SteamClient.IsLoggedOn)
                {
                    var name = Steamworks.SteamClient.Name;

                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        return name;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Info($"CaptainParty: could not read the Steam name ({ex.GetType().Name}); using the machine name.");
            }

            return Environment.MachineName;
        }

        public void Start()
        {
            m_session.Start(ProtocolConstants.DEFAULT_PORT);

            if (m_session.State == SessionState.Faulted)
            {
                Log.Warning($"CaptainParty: {m_session.StatusMessage}");

                return;
            }

            m_discovery.LocalPeerGuid = m_session.LocalPeerGuid;
            m_discovery.AdvertisedPort = m_session.BoundPort;
            m_discovery.Start();
            m_discovery.SetAdvertising(true);

            if (m_discovery.FaultReason != null)
            {
                Log.Warning($"CaptainParty: discovery unavailable ({m_discovery.FaultReason}); other captains will not be found.");
            }
            else
            {
                Log.Info($"CaptainParty: listening on port {m_session.BoundPort}, looking for other captains.");
            }
        }

        private void onInputUpdate(GameTime time)
        {
            m_session.Poll();

            deliverArrivedShipments();
            drainInboundTrades();
            drainTradeResults();

            if (++m_frameCounter < FRAMES_PER_POLL)
            {
                return;
            }

            m_frameCounter = 0;

            pairWithDiscoveredParties();
        }

        /// <summary>
        /// Connects to any compatible captain found on the network.
        /// </summary>
        /// <remarks>
        /// Both sides discover each other at once, so without a tie-break each would dial the other and the pair
        /// would end up with two links. Comparing identities and letting only the lower one dial settles it with
        /// no negotiation.
        /// </remarks>
        private void pairWithDiscoveredParties()
        {
            foreach (var party in m_discovery.GetDiscovered())
            {
                if (!party.IsCompatible(GameVersion, ModSetFingerprint) || m_session.HasPeer(party.PeerGuid))
                {
                    continue;
                }

                if (string.CompareOrdinal(m_session.LocalPeerGuid, party.PeerGuid) >= 0)
                {
                    continue;
                }

                m_session.ConnectTo(party.Address, party.Port, party.PeerGuid);
            }
        }

        /// <summary>
        /// Ships goods to the connected partners.
        /// </summary>
        /// <remarks>
        /// Goods leave our world before the message goes out, and only the amount actually withdrawn is offered.
        /// Sending first and deducting later would let a shipment be created out of nothing whenever the withdrawal
        /// turned out to be short.
        /// </remarks>
        public string SendGoods(ProductProto product, int quantity)
        {
            if (product == null || quantity <= 0)
            {
                return "Nothing to send.";
            }

            if (m_session.PeerCount == 0)
            {
                return "No captain to trade with.";
            }

            var withdrawn = Goods.Withdraw(product, quantity);

            if (withdrawn <= 0)
            {
                return $"No {product.Strings.Name} available to send.";
            }

            var transit = BASE_TRANSIT + TimeSpan.FromTicks(TRANSIT_PER_UNIT.Ticks * Math.Max(withdrawn, 0));

            if (transit > MAX_TRANSIT)
            {
                transit = MAX_TRANSIT;
            }

            var now = DateTime.UtcNow;

            // Goods leave storage immediately but the offer is held until the voyage is over, so the receiver
            // gets them exactly when they arrive rather than needing its own timer.
            m_inTransit.Add(new Shipment
            {
                Product = product,
                Quantity = withdrawn,
                ToCaptain = describePartners(),
                SentUtc = now,
                ArrivesUtc = now + transit
            });

            var message = $"Shipped {withdrawn} {product.Strings.Name.TranslatedString}";

            note(product, -withdrawn, describePartners());

            return message;
        }

        /// <summary>Shipments still at sea, soonest first.</summary>
        public IReadOnlyList<Shipment> InTransit => m_inTransit;

        /// <summary>Transmits any shipment whose voyage has finished.</summary>
        private void deliverArrivedShipments()
        {
            var now = DateTime.UtcNow;

            for (var i = m_inTransit.Count - 1; i >= 0; --i)
            {
                var shipment = m_inTransit[i];

                if (shipment.ArrivesUtc > now)
                {
                    continue;
                }

                m_inTransit.RemoveAt(i);

                m_session.SendTradeOffer(new TradeOfferMessage
                {
                    OfferId = m_nextOfferId++,
                    Kind = TradeKind.Product,
                    ProductId = shipment.Product.Id.Value,
                    Quantity = shipment.Quantity,
                    SenderName = m_session.LocalPeerName
                });
            }
        }

        private void drainInboundTrades()
        {
            InboundTrade trade;

            while ((trade = m_session.TryTakeTrade()) != null)
            {
                var accepted = 0;
                var message = "unknown product";
                var product = findProduct(trade.ProductId);

                if (product != null)
                {
                    accepted = Goods.Deposit(product, trade.Quantity);

                    message = accepted == trade.Quantity
                        ? "accepted"
                        : accepted > 0 ? "partially accepted, no room for the rest" : "no room";

                    note(product, accepted, trade.SenderName);
                }
                else
                {
                    note(null, 0, trade.SenderName);
                }

                // Always answered, including a refusal: the sender has already parted with the goods and needs to
                // know how much landed so the remainder can be given back.
                m_session.SendTradeResult(trade.From, new TradeResultMessage
                {
                    OfferId = trade.OfferId,
                    QuantityAccepted = accepted,
                    Message = message
                });
            }
        }

        private void drainTradeResults()
        {
            InboundTradeResult result;

            while ((result = m_session.TryTakeTradeResult()) != null)
            {

            }
        }

        /// <summary>
        /// Adds a product to our needs list.
        /// </summary>
        /// <remarks>
        /// Needs carry no quantity: a friend sends whatever they can spare, so an exact number would only be a
        /// figure nobody is held to. Zero on the wire means "any amount".
        /// </remarks>
        public void AddNeed(ProductProto product)
        {
            if (product == null)
            {
                return;
            }

            m_ourRequests[product.Id.Value] = 0;

            publishRequests();
        }

        public void RemoveNeed(string productId)
        {
            if (m_ourRequests.Remove(productId))
            {
                publishRequests();
            }
        }

        public IReadOnlyDictionary<string, int> OurRequests => m_ourRequests;

        public IReadOnlyList<PartnerRequests> PartnerRequests => m_session.GetPartnerRequests();

        private void publishRequests()
        {
            var message = new RequestsMessage { CaptainName = m_session.LocalPeerName };

            foreach (var entry in m_ourRequests)
            {
                message.Lines.Add(new RequestLine { ProductId = entry.Key, Quantity = entry.Value });
            }

            m_session.PublishRequests(message);
        }

        public ProductProto FindProduct(string productId)
        {
            return findProduct(productId);
        }

        /// <summary>
        /// Resolves a prototype id received from a partner.
        /// </summary>
        /// <remarks>
        /// Ids only, never display names. Names are localised, so matching on them would work between two English
        /// clients and silently fail between an English and a German one - exactly the kind of bug that only shows
        /// up in front of real players. An unknown id is a clean refusal instead.
        /// </remarks>
        private ProductProto findProduct(string productId)
        {
            if (string.IsNullOrEmpty(productId))
            {
                return null;
            }

            foreach (var product in m_protosDb.All<ProductProto>())
            {
                if (product.Id.Value == productId)
                {
                    return product;
                }
            }

            return null;
        }

        /// <summary>
        /// Records a movement of goods.
        /// </summary>
        /// <remarks>
        /// Signed like a ledger: negative leaving, positive arriving. Keeping the sign rather than two separate
        /// lists means the view can colour and format entries without re-deriving direction.
        /// </remarks>
        private void note(ProductProto product, int delta, string other)
        {
            m_log.Insert(0, new TradeLogEntry
            {
                Product = product,
                Delta = delta,
                Other = other
            });

            if (m_log.Count > MAX_LOG_ENTRIES)
            {
                m_log.RemoveAt(m_log.Count - 1);
            }

            Log.Info($"CaptainParty: {delta:+#;-#;0} {product?.Id.Value ?? "unknown"} with {other}");
        }

        /// <summary>Who a broadcast shipment went to, for the log line.</summary>
        private string describePartners()
        {
            var captains = m_session.Captains;

            return captains.Count == 1 ? captains[0].Name : $"{captains.Count} captains";
        }

        public void Shutdown()
        {
            m_discovery.SetAdvertising(false);
            m_discovery.Dispose();
            m_session.Shutdown("game closing");
        }
    }
}
