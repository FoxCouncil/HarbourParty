// Harbour Party - a Captain of Industry mod.
// Copyright (c) 2023-2026 Fox. Licensed under COI-Open 1.0; see LICENSE.
// https://www.captain-of-industry.com/modding-policy

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace HarbourParty.Protocol
{
    public enum SessionState
    {
        Idle,
        Listening,
        Connecting,
        Connected,
        Faulted
    }

    /// <summary>A shipment that arrived from a partner, waiting to be accepted into the world.</summary>
    public sealed class InboundTrade
    {
        public int OfferId;
        public string ProductId;
        public int Quantity;
        public string SenderName;
        public PeerLink From;
    }

    /// <summary>
    /// A connected captain.
    /// </summary>
    /// <remarks>
    /// Identity is the guid; the name is only a label. Two friends can share a Steam persona name, and keying
    /// anything off the name would make them the same captain.
    /// </remarks>
    public sealed class CaptainInfo
    {
        public string PeerGuid;
        public string Name;
    }

    /// <summary>What a specific captain is asking for.</summary>
    public sealed class PartnerRequests
    {
        public string PeerGuid;
        public string CaptainName;
        public List<RequestLine> Lines = new List<RequestLine>();
    }

    /// <summary>A partner's answer to something we sent them.</summary>
    public sealed class InboundTradeResult
    {
        public int OfferId;
        public int QuantityAccepted;
        public string Message;
    }

    /// <summary>
    /// Owns the network side of a party: listening or connecting, the handshake, and per-turn message exchange.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Deliberately knows nothing about Captain of Industry. It moves opaque payloads and enforces the turn
    /// barrier; deciding what a payload means, and when a turn may advance, belongs to the caller.
    /// </para>
    /// <para>
    /// The host is authoritative for peer ids and relays every peer's commands to every other peer, so a client
    /// only needs one connection. With the two-player case this is barely more than a direct link, but it keeps
    /// the shape right for more peers later.
    /// </para>
    /// </remarks>
    public sealed class PartySession : IDisposable
    {
        private readonly object m_lock = new object();
        private readonly List<PeerLink> m_peers = new List<PeerLink>();
        private readonly Queue<InboundTrade> m_inboundTrades = new Queue<InboundTrade>();
        private readonly Queue<InboundTradeResult> m_inboundResults = new Queue<InboundTradeResult>();

        /// <summary>Latest want list from each partner, keyed by their identity.</summary>
        private readonly Dictionary<string, RequestsMessage> m_partnerRequests = new Dictionary<string, RequestsMessage>();

        /// <summary>Our own want list, re-sent to each partner as they connect.</summary>
        private RequestsMessage m_ourRequests;

        /// <summary>How many ports to try before giving up, so several instances can coexist on one machine.</summary>
        private const int PORT_SCAN_RANGE = 8;

        private readonly HashSet<string> m_dialing = new HashSet<string>();

        /// <summary>
        /// When a peer may be dialled again after a failed or rejected attempt.
        /// </summary>
        /// <remarks>
        /// A peer that already has a link rejects a second one, which faults the caller's link, which drops it,
        /// which makes the caller dial again - a tight loop that churns sockets forever. Backing off breaks it
        /// while still recovering if the peer really did go away.
        /// </remarks>
        private readonly Dictionary<string, DateTime> m_redialAfter = new Dictionary<string, DateTime>();

        private static readonly TimeSpan REDIAL_BACKOFF = TimeSpan.FromSeconds(10);

        private TcpListener m_listener;
        private Thread m_acceptThread;
        private volatile bool m_running;
        private int m_nextPeerId = 1;

        /// <summary>Port actually listening, which is what discovery advertises.</summary>
        public int BoundPort { get; private set; }

        /// <summary>Identity of this run. Ties the TCP handshake back to the discovery beacon.</summary>
        public string LocalPeerGuid { get; set; } = Guid.NewGuid().ToString("N");

        public SessionState State { get; private set; } = SessionState.Idle;

        public string StatusMessage { get; private set; } = "Not connected";


        public string LocalPeerName { get; set; } = Environment.MachineName;

        /// <summary>Identity this peer requires of anyone joining. Set by the caller before hosting or joining.</summary>
        public string GameVersion { get; set; } = string.Empty;

        public string ModSetFingerprint { get; set; } = string.Empty;


        /// <summary>Connected captains, identified by guid and labelled by name.</summary>
        public IReadOnlyList<CaptainInfo> Captains
        {
            get
            {
                lock (m_lock)
                {
                    var captains = new List<CaptainInfo>();

                    foreach (var peer in m_peers)
                    {
                        if (peer.PeerId >= 0 && peer.PeerGuid != null)
                        {
                            captains.Add(new CaptainInfo
                            {
                                PeerGuid = peer.PeerGuid,
                                Name = peer.PeerName ?? "Unknown captain"
                            });
                        }
                    }

                    return captains;
                }
            }
        }

        public IReadOnlyList<string> DescribePeers()
        {
            lock (m_lock)
            {
                var described = new List<string>();

                foreach (var peer in m_peers)
                {
                    described.Add($"#{peer.PeerId} {peer.PeerName ?? "?"} ({peer.RemoteEndPoint}){(peer.IsConnected ? string.Empty : " [lost]")}");
                }

                return described;
            }
        }

        /// <summary>
        /// Starts listening for partners. Every peer does this - there is no host role.
        /// </summary>
        /// <remarks>
        /// The port is a preference, not a requirement: several instances on one machine cannot share a port, and
        /// that is the normal development case here. Whichever port is actually bound is what gets advertised, so
        /// partners still find us.
        /// </remarks>
        public void Start(int preferredPort = ProtocolConstants.DEFAULT_PORT)
        {
            Shutdown();

            m_running = true;

            for (var offset = 0; offset < PORT_SCAN_RANGE; ++offset)
            {
                var port = preferredPort + offset;

                try
                {
                    m_listener = new TcpListener(IPAddress.Any, port);
                    m_listener.Start();

                    BoundPort = port;
                    State = SessionState.Listening;
                    // Port numbers belong in the log, not in front of a player.
                    StatusMessage = "Looking for friends on your network...";

                    m_acceptThread = new Thread(acceptLoop)
                    {
                        IsBackground = true,
                        Name = "HarbourParty accept"
                    };

                    m_acceptThread.Start();

                    return;
                }
                catch (SocketException)
                {
                    // Port taken, most likely by another instance on this machine. Try the next one.
                }
            }

            State = SessionState.Faulted;
            StatusMessage = $"No free port in {preferredPort}-{preferredPort + PORT_SCAN_RANGE - 1}";
        }

        /// <summary>
        /// Dials a discovered partner. Safe to call repeatedly: an existing or in-flight link is not duplicated.
        /// </summary>
        public void ConnectTo(string host, int port, string expectedPeerGuid)
        {
            lock (m_lock)
            {
                if (!m_running || m_dialing.Contains(expectedPeerGuid) || HasPeer(expectedPeerGuid))
                {
                    return;
                }

                if (m_redialAfter.TryGetValue(expectedPeerGuid, out var notBefore) && DateTime.UtcNow < notBefore)
                {
                    return;
                }

                m_dialing.Add(expectedPeerGuid);
            }

            // Connecting blocks, and against a vanished peer it blocks for a while. Doing it on a worker keeps the
            // game's main thread responsive.
            var thread = new Thread(() => connect(host, port, expectedPeerGuid))
            {
                IsBackground = true,
                Name = $"HarbourParty dial {host}:{port}"
            };

            thread.Start();
        }

        private void connect(string host, int port, string expectedPeerGuid)
        {
            try
            {
                var client = new TcpClient();
                client.Connect(host, port);

                // Tagged before the handshake completes, not after. Waiting for the Welcome to learn who this is
                // leaves a window where the next discovery scan sees no matching peer and dials again - which is
                // how one partner turned into forty-two.
                var link = new PeerLink(client) { PeerGuid = expectedPeerGuid };

                link.Send(new HelloMessage
                {
                    ProtocolVersion = ProtocolConstants.PROTOCOL_VERSION,
                    PeerName = LocalPeerName,
                    GameVersion = GameVersion,
                    ModSetFingerprint = ModSetFingerprint,
                    PeerGuid = LocalPeerGuid
                }.Serialize());

                lock (m_lock)
                {
                    m_peers.Add(link);
                }
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not reach {host}:{port}: {ex.Message}";
            }
            finally
            {
                lock (m_lock)
                {
                    m_dialing.Remove(expectedPeerGuid);
                    m_redialAfter[expectedPeerGuid] = DateTime.UtcNow + REDIAL_BACKOFF;
                }
            }
        }

        public bool HasPeer(string peerGuid)
        {
            lock (m_lock)
            {
                foreach (var peer in m_peers)
                {
                    if (peer.PeerGuid == peerGuid)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        private bool hasOtherPeerWithGuid(PeerLink exclude, string peerGuid)
        {
            if (string.IsNullOrEmpty(peerGuid))
            {
                return false;
            }

            foreach (var peer in m_peers)
            {
                if (!ReferenceEquals(peer, exclude) && peer.PeerGuid == peerGuid && peer.ClosingReason == null)
                {
                    return true;
                }
            }

            return false;
        }

        private void acceptLoop()
        {
            while (m_running)
            {
                try
                {
                    var client = m_listener.AcceptTcpClient();
                    var link = new PeerLink(client);

                    lock (m_lock)
                    {
                        m_peers.Add(link);
                    }

                    // The id is assigned only after the Hello is validated, so a rejected peer never occupies one.
                    StatusMessage = $"Peer connecting from {link.RemoteEndPoint}";
                }
                catch (SocketException)
                {
                    // Listener stopped, or the accept was interrupted by shutdown.
                    return;
                }
                catch (Exception ex)
                {
                    StatusMessage = $"Accept failed: {ex.Message}";

                    return;
                }
            }
        }

        /// <summary>
        /// Drains every peer's inbound queue and updates session state. Must be called regularly from the thread
        /// that owns the game state; nothing else in this class touches the caller's world.
        /// </summary>
        public void Poll()
        {
            lock (m_lock)
            {
                for (var i = m_peers.Count - 1; i >= 0; --i)
                {
                    var peer = m_peers[i];

                    object message;

                    while ((message = peer.TryDequeue()) != null)
                    {
                        handleMessage(peer, message);
                    }

                    // A deliberate close carries the interesting reason, so it is reported instead of the generic
                    // "connection lost" that follows it.
                    if (peer.IsClosing)
                    {
                        if (peer.IsCloseDue)
                        {
                            if (peer.ClosingReason != null)
                            {
                                StatusMessage = peer.ClosingReason;
                            }

                            dropPeer(peer, i);
                        }

                        continue;
                    }

                    if (!peer.IsConnected)
                    {
                        // An empty fault reason means an ordinary disconnect; do not overwrite a more useful
                        // message with a blank one.
                        if (!string.IsNullOrEmpty(peer.FaultReason))
                        {
                            StatusMessage = $"Peer {peer.PeerName ?? peer.RemoteEndPoint} lost: {peer.FaultReason}";
                        }

                        dropPeer(peer, i);
                    }
                }
            }
        }

        private void dropPeer(PeerLink peer, int index)
        {
            peer.Dispose();
            m_peers.RemoveAt(index);

            // Their requests leave with them. Keeping the entry meant a captain who had quit still appeared to be
            // asking for goods: the list showed needs nobody was waiting for, and any attempt to ship against one
            // failed against a peer guid that no longer resolved.
            m_partnerRequests.Remove(peer.PeerGuid ?? peer.RemoteEndPoint);
        }

        private void handleMessage(PeerLink peer, object message)
        {
            switch (message)
            {
                case HelloMessage hello:
                {
                    handleHello(peer, hello);

                    break;
                }

                case WelcomeMessage welcome:
                {
                    if (welcome.Accepted)
                    {
                        peer.PeerGuid = welcome.PeerGuid;
                        peer.PeerName = welcome.PeerName;
                        peer.PeerId = welcome.AssignedPeerId;

                        State = SessionState.Connected;
                        StatusMessage = $"Trading with {welcome.PeerName}";

                        sendOurRequestsTo(peer);
                    }
                    else
                    {
                        StatusMessage = $"{welcome.PeerName ?? "Partner"} declined: {welcome.RejectReason}";

                        peer.ScheduleClose(StatusMessage, TimeSpan.FromMilliseconds(250));
                    }

                    break;
                }

                case TradeOfferMessage offer:
                {
                    m_inboundTrades.Enqueue(new InboundTrade
                    {
                        OfferId = offer.OfferId,
                        ProductId = offer.ProductId,
                        Quantity = offer.Quantity,
                        SenderName = offer.SenderName,
                        From = peer
                    });

                    break;
                }

                case RequestsMessage requests:
                {
                    m_partnerRequests[peer.PeerGuid ?? peer.RemoteEndPoint] = requests;

                    break;
                }

                case TradeResultMessage result:
                {
                    m_inboundResults.Enqueue(new InboundTradeResult
                    {
                        OfferId = result.OfferId,
                        QuantityAccepted = result.QuantityAccepted,
                        Message = result.Message
                    });

                    break;
                }

                case PingMessage ping when !ping.IsReply:
                {
                    peer.Send(new PingMessage { SentTicks = ping.SentTicks, IsReply = true }.Serialize());

                    break;
                }

                case ByeMessage bye:
                {
                    StatusMessage = $"Peer {peer.PeerName ?? peer.RemoteEndPoint} left: {bye.Reason}";

                    peer.Dispose();

                    break;
                }
            }
        }

        private void handleHello(PeerLink peer, HelloMessage hello)
        {
            // Second link from a partner we already have. Both sides can dial at once, and a peer that retries
            // will otherwise pile up connections that all get broadcast to.
            if (hasOtherPeerWithGuid(peer, hello.PeerGuid))
            {
                // Silent: the caller is retrying a link we already have, and saying so every time buries the
                // log in noise that looks like a fault when nothing is wrong.
                peer.ScheduleClose(null, TimeSpan.FromMilliseconds(250));

                return;
            }

            var reject = validateHello(hello);

            if (reject != null)
            {
                peer.Send(new WelcomeMessage
                {
                    Accepted = false,
                    RejectReason = reject,
                    PeerGuid = LocalPeerGuid,
                    PeerName = LocalPeerName
                }.Serialize());

                peer.ScheduleClose($"Declined {hello.PeerName}: {reject}", TimeSpan.FromMilliseconds(750));

                StatusMessage = $"Declined {hello.PeerName}: {reject}";

                return;
            }

            peer.PeerId = m_nextPeerId++;
            peer.PeerName = hello.PeerName;
            peer.PeerGuid = hello.PeerGuid;

            peer.Send(new WelcomeMessage
            {
                Accepted = true,
                RejectReason = string.Empty,
                AssignedPeerId = peer.PeerId,
                PeerGuid = LocalPeerGuid,
                PeerName = LocalPeerName,
            }.Serialize());

            State = SessionState.Connected;
            StatusMessage = $"Trading with {hello.PeerName}";

            sendOurRequestsTo(peer);
        }

        private void sendOurRequestsTo(PeerLink peer)
        {
            if (m_ourRequests != null)
            {
                peer.Send(m_ourRequests.Serialize());
            }
        }

        /// <summary>
        /// Everything here is a hard mismatch rather than a warning: lockstep assumes both sides run the same
        /// program, and letting a mismatched peer in only converts an immediate clear error into a desync later.
        /// </summary>
        private string validateHello(HelloMessage hello)
        {
            if (hello.ProtocolVersion != ProtocolConstants.PROTOCOL_VERSION)
            {
                return $"protocol version {hello.ProtocolVersion} does not match host's {ProtocolConstants.PROTOCOL_VERSION}";
            }

            // Compared outright, including when a side sends nothing. Skipping the check on an empty string let
            // any peer opt out of validation just by omitting the field, which made the check advisory rather
            // than enforced.
            if (hello.GameVersion != GameVersion)
            {
                return $"game version '{hello.GameVersion}' does not match host's '{GameVersion}'";
            }

            if (hello.ModSetFingerprint != ModSetFingerprint)
            {
                return $"mod '{hello.ModSetFingerprint}' does not match host's '{ModSetFingerprint}'";
            }

            return null;
        }

        /// <summary>
        /// Sends goods to one specific captain.
        /// </summary>
        /// <remarks>
        /// Targeted rather than broadcast. Broadcasting meant a shipment meant for one friend was delivered to
        /// everyone connected, quietly multiplying the goods that left storage.
        /// </remarks>
        public bool SendTradeOfferTo(string peerGuid, TradeOfferMessage offer)
        {
            lock (m_lock)
            {
                foreach (var peer in m_peers)
                {
                    if (peer.PeerGuid == peerGuid && peer.PeerId >= 0)
                    {
                        peer.Send(offer.Serialize());

                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>Answers a shipment on the link it arrived on, so the sender learns what actually landed.</summary>
        public void SendTradeResult(PeerLink to, TradeResultMessage result)
        {
            to?.Send(result.Serialize());
        }

        private void broadcast(byte[] frame)
        {
            lock (m_lock)
            {
                foreach (var peer in m_peers)
                {
                    peer.Send(frame);
                }
            }
        }

        /// <summary>
        /// Publishes our want list and remembers it, so partners connecting later are told without the caller
        /// having to notice and re-send.
        /// </summary>
        public void PublishRequests(RequestsMessage requests)
        {
            m_ourRequests = requests;

            broadcast(requests.Serialize());
        }

        public IReadOnlyList<PartnerRequests> GetPartnerRequests()
        {
            lock (m_lock)
            {
                var all = new List<PartnerRequests>();

                foreach (var entry in m_partnerRequests)
                {
                    all.Add(new PartnerRequests
                    {
                        PeerGuid = entry.Key,
                        CaptainName = entry.Value.CaptainName,
                        Lines = entry.Value.Lines
                    });
                }

                return all;
            }
        }

        public InboundTrade TryTakeTrade()
        {
            lock (m_lock)
            {
                return m_inboundTrades.Count > 0 ? m_inboundTrades.Dequeue() : null;
            }
        }

        public InboundTradeResult TryTakeTradeResult()
        {
            lock (m_lock)
            {
                return m_inboundResults.Count > 0 ? m_inboundResults.Dequeue() : null;
            }
        }

        public void Shutdown(string reason = "session ended")
        {
            m_running = false;

            lock (m_lock)
            {
                foreach (var peer in m_peers)
                {
                    if (peer.IsConnected)
                    {
                        peer.Send(new ByeMessage { Reason = reason }.Serialize());
                    }

                    peer.Dispose();
                }

                m_peers.Clear();
                m_inboundTrades.Clear();
                m_inboundResults.Clear();
                m_partnerRequests.Clear();
            }

            try
            {
                m_listener?.Stop();
            }
            catch (Exception)
            {
                // Already stopped.
            }

            m_listener = null;
            State = SessionState.Idle;
            StatusMessage = "Not connected";
        }

        public void Dispose()
        {
            Shutdown();
        }
    }
}
