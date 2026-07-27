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

        private readonly PartySession m_session = new PartySession();
        private readonly LanDiscovery m_discovery = new LanDiscovery();
        private readonly ProtosDb m_protosDb;
        private readonly List<string> m_log = new List<string>();

        private int m_frameCounter;
        private int m_nextOfferId = 1;

        public PartySession Session => m_session;

        public LanDiscovery Discovery => m_discovery;

        public string GameVersion { get; }

        public string ModSetFingerprint { get; }

        /// <summary>Most recent trade activity, newest first, for showing in the trade tab.</summary>
        public IReadOnlyList<string> RecentActivity => m_log;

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
            m_discovery.LocalPeerName = m_session.LocalPeerName;

            gameLoop.InputUpdate.AddNonSaveable(this, onInputUpdate);

            Start();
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

            m_session.SendTradeOffer(new TradeOfferMessage
            {
                OfferId = m_nextOfferId++,
                ProductId = product.Id.Value,
                Quantity = withdrawn,
                SenderName = m_session.LocalPeerName
            });

            var message = $"Sent {withdrawn} {product.Strings.Name}";

            note(message);

            return message;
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

                    // Fulfilling a request reduces what we are still asking for, so a partner sending the rest
                    // later is not told we still want the full amount.
                    reduceRequest(trade.ProductId, accepted);

                    message = accepted == trade.Quantity
                        ? "accepted"
                        : accepted > 0 ? "partially accepted, no room for the rest" : "no room";

                    note($"Received {accepted} of {trade.Quantity} {product.Strings.Name} from {trade.SenderName}");
                }
                else
                {
                    note($"{trade.SenderName} sent '{trade.ProductId}', which does not exist here");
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
                note($"Partner accepted {result.QuantityAccepted} ({result.Message})");
            }
        }

        /// <summary>Adds or replaces a line on our want list and tells every partner.</summary>
        public void SetRequest(ProductProto product, int quantity)
        {
            if (product == null)
            {
                return;
            }

            if (quantity <= 0)
            {
                m_ourRequests.Remove(product.Id.Value);
            }
            else
            {
                m_ourRequests[product.Id.Value] = quantity;
            }

            publishRequests();
        }

        public IReadOnlyDictionary<string, int> OurRequests => m_ourRequests;

        public IReadOnlyList<RequestsMessage> PartnerRequests => m_session.GetPartnerRequests();

        private void reduceRequest(string productId, int fulfilled)
        {
            if (fulfilled <= 0 || !m_ourRequests.TryGetValue(productId, out var wanted))
            {
                return;
            }

            var left = wanted - fulfilled;

            if (left > 0)
            {
                m_ourRequests[productId] = left;
            }
            else
            {
                m_ourRequests.Remove(productId);
            }

            publishRequests();
        }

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

        private void note(string message)
        {
            m_log.Insert(0, message);

            if (m_log.Count > 8)
            {
                m_log.RemoveAt(m_log.Count - 1);
            }

            Log.Info($"CaptainParty: {message}");
        }

        public void Shutdown()
        {
            m_discovery.SetAdvertising(false);
            m_discovery.Dispose();
            m_session.Shutdown("game closing");
        }
    }
}
