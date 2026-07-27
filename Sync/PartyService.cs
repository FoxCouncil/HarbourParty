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
        /// Cooldown after a shipment before the same captain can be sent to again.
        /// </summary>
        /// <remarks>
        /// Trading between worlds bypasses the logistics that make production interesting, so it is deliberately
        /// slow. Scaled by amount rather than flat: a five-unit favour should not cost the same wait as emptying
        /// a warehouse, or the cheapest play becomes hoarding everything into one huge dump per cooldown.
        /// </remarks>
        private static readonly TimeSpan BASE_COOLDOWN = TimeSpan.FromMinutes(1);

        /// <summary>Extra wait per unit shipped, so a big shipment costs proportionally more.</summary>
        private static readonly TimeSpan COOLDOWN_PER_UNIT = TimeSpan.FromMilliseconds(24);

        /// <summary>Ceiling so an accidental huge shipment cannot lock trading out for an evening.</summary>
        private static readonly TimeSpan MAX_COOLDOWN = TimeSpan.FromMinutes(10);

        /// <summary>When each captain can next be shipped to, keyed by their guid.</summary>
        private readonly Dictionary<string, DateTime> m_cooldownUntil = new Dictionary<string, DateTime>();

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

            var blockedFor = CooldownRemaining();

            if (blockedFor > TimeSpan.Zero)
            {
                return $"Shipping again in {describe(blockedFor)}.";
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

            startCooldown(withdrawn);

            var message = $"Sent {withdrawn} {product.Strings.Name.TranslatedString}";

            note(product, -withdrawn, describePartners());

            return message;
        }

        /// <summary>How long until anything can be shipped again, or zero when ready.</summary>
        public TimeSpan CooldownRemaining()
        {
            var longest = TimeSpan.Zero;
            var now = DateTime.UtcNow;

            foreach (var entry in m_cooldownUntil)
            {
                var left = entry.Value - now;

                if (left > longest)
                {
                    longest = left;
                }
            }

            return longest;
        }

        private void startCooldown(int amount)
        {
            var wait = BASE_COOLDOWN + TimeSpan.FromTicks(COOLDOWN_PER_UNIT.Ticks * Math.Max(amount, 0));

            if (wait > MAX_COOLDOWN)
            {
                wait = MAX_COOLDOWN;
            }

            var until = DateTime.UtcNow + wait;

            foreach (var captain in m_session.Captains)
            {
                m_cooldownUntil[captain.PeerGuid] = until;
            }
        }

        private static string describe(TimeSpan span)
        {
            return span.TotalMinutes >= 1
                ? $"{(int)span.TotalMinutes}m {span.Seconds}s"
                : $"{Math.Max(span.Seconds, 1)}s";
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
