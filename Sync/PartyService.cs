// Harbour Party - a Captain of Industry mod.
// Copyright (c) 2023-2026 Fox. Licensed under COI-Open 1.0; see LICENSE.
// https://www.captain-of-industry.com/modding-policy

using System;
using System.Collections.Generic;
using HarbourParty.Protocol;
using Mafi;
using Mafi.Core;
using Mafi.Core.GameLoop;
using Mafi.Core.Products;
using System.IO;
using Mafi.Core.Prototypes;

namespace HarbourParty.Sync
{
    /// <summary>Goods sent but not yet acknowledged, kept so a partial acceptance can be refunded.</summary>
    public sealed class ProductQuantityInFlight
    {
        public ProductProto Product;
        public int Quantity;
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

        private readonly PartySession m_session = new PartySession();
        private readonly LanDiscovery m_discovery = new LanDiscovery();
        private readonly ProtosDb m_protosDb;
        private readonly string m_saveKey;
        private readonly List<TradeLogEntry> m_log = new List<TradeLogEntry>();

        private int m_frameCounter;
        private int m_nextOfferId = 1;

        /// <summary>What each in-flight offer contained, so an unaccepted remainder can be given back.</summary>
        private readonly Dictionary<int, ProductQuantityInFlight> m_inFlight = new Dictionary<int, ProductQuantityInFlight>();

        public PartySession Session => m_session;

        public LanDiscovery Discovery => m_discovery;

        public string GameVersion { get; }

        public string ModSetFingerprint { get; }

        /// <summary>Most recent trade activity, newest first, for showing in the trade tab.</summary>
        public IReadOnlyList<TradeLogEntry> RecentActivity => m_log;

        /// <summary>
        /// Empties the trade log. The log is per-session and never written to disk, so this is the only
        /// housekeeping it needs.
        /// </summary>
        public void ClearActivity()
        {
            m_log.Clear();
        }

        /// <summary>What this captain is asking partners for, keyed by product id.</summary>
        /// <summary>
        /// Product ids this captain wants. A set, not a map: a need is a yes-or-no wish for a product, with no
        /// amount attached, and the quantity that used to sit here was never set to anything but zero.
        /// </summary>
        private readonly HashSet<string> m_ourRequests = new HashSet<string>();

        public WorldGoods Goods { get; }

        public PartyService(ProtosDb protosDb, WorldGoods goods, IGameLoopEvents gameLoop, string gameVersion, string modSetFingerprint, string saveKey)
        {
            m_protosDb = protosDb;
            Goods = goods;
            m_saveKey = saveKey;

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

            loadNeeds();

            // Announce them straight away. Restoring the list only put it on our own screen: partners learn what
            // we want from a Requests message, and one is sent on connect only if we have already published. A
            // need loaded from a save therefore stayed invisible to everyone until the player happened to edit
            // the list, so a request that survived a restart could never be fulfilled.
            publishRequests();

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
                Log.Info($"HarbourParty: could not read the Steam name ({ex.GetType().Name}); using the machine name.");
            }

            return Environment.MachineName;
        }

        public void Start()
        {
            m_session.Start(ProtocolConstants.DEFAULT_PORT);

            if (m_session.State == SessionState.Faulted)
            {
                Log.Warning($"HarbourParty: {m_session.StatusMessage}");

                return;
            }

            m_discovery.LocalPeerGuid = m_session.LocalPeerGuid;
            m_discovery.AdvertisedPort = m_session.BoundPort;
            m_discovery.Start();
            m_discovery.SetAdvertising(true);

            if (m_discovery.FaultReason != null)
            {
                Log.Warning($"HarbourParty: discovery unavailable ({m_discovery.FaultReason}); other captains will not be found.");
            }
            else
            {
                Log.Info($"HarbourParty: listening on port {m_session.BoundPort} as '{m_session.LocalPeerName}'; mod set is '{ModSetFingerprint}'.");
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
        public string SendGoods(string toCaptainGuid, ProductProto product, int quantity)
        {
            if (product == null || quantity <= 0)
            {
                return "Nothing to send.";
            }

            if (string.IsNullOrEmpty(toCaptainGuid))
            {
                return "Pick a captain to send to.";
            }

            var withdrawn = Goods.Withdraw(product, quantity);

            if (withdrawn <= 0)
            {
                return $"No {product.Strings.Name} available to send.";
            }

            var offerId = m_nextOfferId++;

            var delivered = m_session.SendTradeOfferTo(toCaptainGuid, new TradeOfferMessage
            {
                OfferId = offerId,
                ProductId = product.Id.Value,
                Quantity = withdrawn,
                SenderName = m_session.LocalPeerName
            });

            if (!delivered)
            {
                // That captain went away between the click and the send; put the goods back rather than
                // destroying them.
                Goods.Deposit(product, withdrawn);

                return "That captain is no longer connected.";
            }

            m_inFlight[offerId] = new ProductQuantityInFlight { Product = product, Quantity = withdrawn };

            var message = $"Sent {withdrawn} {product.Strings.Name.TranslatedString}";

            note(product, -withdrawn, nameOf(toCaptainGuid));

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

        /// <summary>
        /// Reconciles a partner's answer with what we actually sent.
        /// </summary>
        /// <remarks>
        /// A receiver can take less than was offered - their storage may be full, or the product unknown to them.
        /// The goods have already left here, so anything they could not take must be put back or it is destroyed
        /// outright. This loop previously did nothing, which quietly ate the remainder of every partial delivery.
        /// </remarks>
        private void drainTradeResults()
        {
            InboundTradeResult result;

            while ((result = m_session.TryTakeTradeResult()) != null)
            {
                if (!m_inFlight.TryGetValue(result.OfferId, out var sent))
                {
                    continue;
                }

                m_inFlight.Remove(result.OfferId);

                var returned = sent.Quantity - result.QuantityAccepted;

                if (returned <= 0)
                {
                    continue;
                }

                var putBack = Goods.Deposit(sent.Product, returned);

                note(sent.Product, putBack, "returned");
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

            m_ourRequests.Add(product.Id.Value);

            saveNeeds();
            publishRequests();
        }

        public void RemoveNeed(string productId)
        {
            if (m_ourRequests.Remove(productId))
            {
                saveNeeds();
                publishRequests();
            }
        }

        public IReadOnlyCollection<string> OurRequests => m_ourRequests;

        public IReadOnlyList<PartnerRequests> PartnerRequests => m_session.GetPartnerRequests();

        /// <summary>
        /// Where the needs list is kept between sessions.
        /// </summary>
        /// <remarks>
        /// A plain file beside the game's own data rather than save state. Needs are a personal shopping list,
        /// not world state - and putting mod data in the save file is what broke saving twice while building
        /// this, so the risk is not worth taking for a handful of product ids.
        /// </remarks>
        private string needsFilePath
        {
            get
            {
                var root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                var dir = Path.Combine(root, "Captain of Industry", "HarbourParty");

                Directory.CreateDirectory(dir);

                // Keyed per save: a shopping list belongs to one playthrough, not to every game on the machine.
                return Path.Combine(dir, $"needs-{sanitise(m_saveKey)}.txt");
            }
        }

        /// <summary>Strips anything a file name cannot carry, since the key comes from a player-typed save name.</summary>
        private static string sanitise(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return "default";
            }

            var clean = new System.Text.StringBuilder();

            foreach (var c in key)
            {
                clean.Append(char.IsLetterOrDigit(c) ? c : '_');
            }

            return clean.ToString();
        }

        private void saveNeeds()
        {
            try
            {
                File.WriteAllLines(needsFilePath, new List<string>(m_ourRequests));
            }
            catch (Exception ex)
            {
                Log.Warning($"HarbourParty: could not save your needs list: {ex.Message}");
            }
        }

        private void loadNeeds()
        {
            try
            {
                if (!File.Exists(needsFilePath))
                {
                    return;
                }

                foreach (var line in File.ReadAllLines(needsFilePath))
                {
                    var productId = line.Trim();

                    // Kept even when the product is unknown right now: a mod may simply not be loaded yet, and
                    // silently dropping the line would lose the request without saying so.
                    if (productId.Length > 0)
                    {
                        m_ourRequests.Add(productId);
                    }
                }

                Log.Info($"HarbourParty: restored {m_ourRequests.Count} need(s).");
            }
            catch (Exception ex)
            {
                Log.Warning($"HarbourParty: could not read your needs list: {ex.Message}");
            }
        }

        private void publishRequests()
        {
            var message = new RequestsMessage { CaptainName = m_session.LocalPeerName };

            foreach (var productId in m_ourRequests)
            {
                message.Lines.Add(new RequestLine { ProductId = productId });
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

            Log.Info($"HarbourParty: {delta:+#;-#;0} {product?.Id.Value ?? "unknown"} with {other}");
        }

        /// <summary>Name of a captain, for the log line.</summary>
        private string nameOf(string peerGuid)
        {
            foreach (var captain in m_session.Captains)
            {
                if (captain.PeerGuid == peerGuid)
                {
                    return captain.Name;
                }
            }

            return "unknown captain";
        }

        public void Shutdown()
        {
            m_discovery.SetAdvertising(false);
            m_discovery.Dispose();
            m_session.Shutdown("game closing");
        }
    }
}
