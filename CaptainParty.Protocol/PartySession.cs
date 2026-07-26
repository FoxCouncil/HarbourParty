using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace CaptainParty.Protocol
{
    public enum SessionRole
    {
        None,
        Host,
        Client
    }

    public enum SessionState
    {
        Idle,
        Listening,
        Connecting,
        Connected,
        Faulted
    }

    /// <summary>
    /// Describes what arrived from the network, in the order it should be applied.
    /// </summary>
    public sealed class InboundCommands
    {
        public int Turn;
        public int OriginPeerId;
        public List<byte[]> Payloads;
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
        private readonly Queue<InboundCommands> m_readyCommands = new Queue<InboundCommands>();

        /// <summary>Turns each peer has declared finished, keyed by peer id.</summary>
        private readonly Dictionary<int, int> m_peerTurnEnd = new Dictionary<int, int>();

        private readonly Dictionary<int, long> m_peerStateHash = new Dictionary<int, long>();

        /// <summary>How many ports to try before giving up, so several instances can coexist on one machine.</summary>
        private const int PORT_SCAN_RANGE = 8;

        private readonly HashSet<string> m_dialing = new HashSet<string>();

        private TcpListener m_listener;
        private Thread m_acceptThread;
        private volatile bool m_running;
        private int m_nextPeerId = 1;

        /// <summary>Port actually listening, which is what discovery advertises.</summary>
        public int BoundPort { get; private set; }

        /// <summary>Identity of this run. Ties the TCP handshake back to the discovery beacon.</summary>
        public string LocalPeerGuid { get; set; } = Guid.NewGuid().ToString("N");

        public SessionRole Role { get; private set; } = SessionRole.None;

        public SessionState State { get; private set; } = SessionState.Idle;

        public string StatusMessage { get; private set; } = "Not connected";

        /// <summary>Our own id. The host is always 0; clients are assigned during the handshake.</summary>
        public int LocalPeerId { get; private set; }

        public string LocalPeerName { get; set; } = Environment.MachineName;

        /// <summary>Identity this peer requires of anyone joining. Set by the caller before hosting or joining.</summary>
        public string GameVersion { get; set; } = string.Empty;

        public string ModSetFingerprint { get; set; } = string.Empty;

        public int PeerCount
        {
            get
            {
                lock (m_lock)
                {
                    return m_peers.Count;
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
                    StatusMessage = $"Looking for partners on port {port}";

                    m_acceptThread = new Thread(acceptLoop)
                    {
                        IsBackground = true,
                        Name = "CaptainParty accept"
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

                m_dialing.Add(expectedPeerGuid);
            }

            // Connecting blocks, and against a vanished peer it blocks for a while. Doing it on a worker keeps the
            // game's main thread responsive.
            var thread = new Thread(() => connect(host, port, expectedPeerGuid))
            {
                IsBackground = true,
                Name = $"CaptainParty dial {host}:{port}"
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
                    if (peer.ClosingReason != null)
                    {
                        if (peer.IsCloseDue)
                        {
                            StatusMessage = peer.ClosingReason;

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

            if (peer.PeerId >= 0)
            {
                m_peerTurnEnd.Remove(peer.PeerId);
                m_peerStateHash.Remove(peer.PeerId);
            }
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
                    }
                    else
                    {
                        StatusMessage = $"{welcome.PeerName ?? "Partner"} declined: {welcome.RejectReason}";

                        peer.ScheduleClose(StatusMessage, TimeSpan.FromMilliseconds(250));
                    }

                    break;
                }

                case CommandsMessage commands:
                {
                    m_readyCommands.Enqueue(new InboundCommands
                    {
                        Turn = commands.Turn,
                        OriginPeerId = commands.OriginPeerId,
                        Payloads = commands.Payloads
                    });

                    break;
                }

                case TurnEndMessage turnEnd:
                {
                    m_peerTurnEnd[turnEnd.PeerId] = turnEnd.Turn;
                    m_peerStateHash[turnEnd.PeerId] = turnEnd.StateHash;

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
                peer.ScheduleClose($"Duplicate link from {hello.PeerName}", TimeSpan.FromMilliseconds(250));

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
                StartTurn = 0
            }.Serialize());

            State = SessionState.Connected;
            StatusMessage = $"Trading with {hello.PeerName}";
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

            if (!string.IsNullOrEmpty(GameVersion) && !string.IsNullOrEmpty(hello.GameVersion) && hello.GameVersion != GameVersion)
            {
                return $"game version '{hello.GameVersion}' does not match host's '{GameVersion}'";
            }

            if (!string.IsNullOrEmpty(ModSetFingerprint) && !string.IsNullOrEmpty(hello.ModSetFingerprint) && hello.ModSetFingerprint != ModSetFingerprint)
            {
                return "active mod set does not match the host's";
            }

            return null;
        }

        public void SendCommands(int turn, List<byte[]> payloads)
        {
            var frame = new CommandsMessage
            {
                Turn = turn,
                OriginPeerId = LocalPeerId,
                Payloads = payloads
            }.Serialize();

            broadcast(frame);
        }

        public void SendTurnEnd(int turn, long stateHash)
        {
            var frame = new TurnEndMessage
            {
                Turn = turn,
                PeerId = LocalPeerId,
                StateHash = stateHash
            }.Serialize();

            broadcast(frame);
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
        /// Takes the next batch of received commands, or null when none are pending.
        /// </summary>
        public InboundCommands TryTakeCommands()
        {
            lock (m_lock)
            {
                return m_readyCommands.Count > 0 ? m_readyCommands.Dequeue() : null;
            }
        }

        /// <summary>
        /// Whether every connected peer has declared the given turn finished. The caller must not simulate past a
        /// turn until this is true, or the peers will diverge.
        /// </summary>
        public bool AllPeersEndedTurn(int turn)
        {
            lock (m_lock)
            {
                foreach (var peer in m_peers)
                {
                    if (peer.PeerId < 0)
                    {
                        // Still mid-handshake, so it owes us nothing yet.
                        continue;
                    }

                    if (!m_peerTurnEnd.TryGetValue(peer.PeerId, out var ended) || ended < turn)
                    {
                        return false;
                    }
                }

                return true;
            }
        }

        /// <summary>
        /// Returns the peer id whose state hash disagrees with the given local hash, or -1 when all agree. Peers
        /// that reported 0 are treated as "did not compute one" and skipped.
        /// </summary>
        public int FindDesyncedPeer(long localHash)
        {
            if (localHash == 0)
            {
                return -1;
            }

            lock (m_lock)
            {
                foreach (var entry in m_peerStateHash)
                {
                    if (entry.Value != 0 && entry.Value != localHash)
                    {
                        return entry.Key;
                    }
                }

                return -1;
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
                m_peerTurnEnd.Clear();
                m_peerStateHash.Clear();
                m_readyCommands.Clear();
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
            Role = SessionRole.None;
            State = SessionState.Idle;
            StatusMessage = "Not connected";
        }

        public void Dispose()
        {
            Shutdown();
        }
    }
}
