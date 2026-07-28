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
    /// <summary>
    /// A party seen on the local network.
    /// </summary>
    public sealed class DiscoveredParty
    {
        public string PeerName;
        public string GameVersion;
        public string ModSetFingerprint;
        public string PeerGuid;
        public string Address;
        public int Port;
        public DateTime LastSeenUtc;

        /// <summary>Whether this party could actually be joined, or only listed with the reason it cannot.</summary>
        /// <summary>
        /// Whether this party can actually be played with.
        /// </summary>
        /// <remarks>
        /// An empty fingerprint on either side means "no constraint", which is how the handshake already treats
        /// it. Discovery demanding an exact match was stricter than the handshake, so a peer that would have been
        /// accepted on connect was filtered out before anyone could try.
        /// </remarks>
        public bool IsCompatible(string gameVersion, string modSetFingerprint)
        {
            if (GameVersion != gameVersion)
            {
                return false;
            }

            if (string.IsNullOrEmpty(ModSetFingerprint) || string.IsNullOrEmpty(modSetFingerprint))
            {
                return true;
            }

            return ModSetFingerprint == modSetFingerprint;
        }

        public string Describe(string localGameVersion, string localModSet)
        {
            var suffix = IsCompatible(localGameVersion, localModSet)
                ? string.Empty
                : GameVersion != localGameVersion
                    ? $"  [game {GameVersion}]"
                    : "  [different mods]";

            return $"{PeerName}  {Address}:{Port}{suffix}";
        }
    }

    /// <summary>
    /// Announces this party on the LAN and listens for others, so peers find each other without anyone typing an
    /// IP address.
    /// </summary>
    /// <remarks>
    /// <para>
    /// UDP broadcast on a fixed port. Each instance sends a small beacon on an interval and keeps a table of what
    /// it has heard; entries expire so a party that quits disappears on its own rather than lingering as a dead
    /// entry someone tries to join.
    /// </para>
    /// <para>
    /// The socket sets ReuseAddress specifically so several instances on one machine can bind the same port. That
    /// is not an edge case here: testing a party against a peer on the same box is the normal development loop.
    /// </para>
    /// </remarks>
    public sealed class LanDiscovery : IDisposable
    {
        public const int DISCOVERY_PORT = 27961;

        /// <summary>
        /// Identifies our beacons so unrelated broadcast traffic on this port is ignored.
        /// </summary>
        /// <remarks>
        /// ASCII "HP01". Changing it makes older builds invisible to this one rather than letting them half-parse
        /// a beacon, which is the right outcome when the wire format is not guaranteed compatible.
        /// </remarks>
        private const uint MAGIC = 0x48503031;

        private static readonly TimeSpan BEACON_INTERVAL = TimeSpan.FromSeconds(1);

        /// <summary>Generous enough to survive a few dropped datagrams, short enough that a dead party vanishes quickly.</summary>
        private static readonly TimeSpan ENTRY_LIFETIME = TimeSpan.FromSeconds(5);

        private readonly object m_lock = new object();
        private readonly Dictionary<string, DiscoveredParty> m_discovered = new Dictionary<string, DiscoveredParty>();

        private UdpClient m_socket;
        private Thread m_listenThread;
        private Thread m_beaconThread;
        private volatile bool m_running;
        private volatile bool m_advertising;

        public string LocalPeerName { get; set; } = Environment.MachineName;

        /// <summary>Identity of this run, used to recognise our own beacon and to key discovered parties.</summary>
        public string LocalPeerGuid { get; set; } = Guid.NewGuid().ToString("N");

        public string GameVersion { get; set; } = string.Empty;

        public string ModSetFingerprint { get; set; } = string.Empty;

        /// <summary>TCP port advertised to peers. Only meaningful while advertising.</summary>
        public int AdvertisedPort { get; set; } = ProtocolConstants.DEFAULT_PORT;

        public string FaultReason { get; private set; }

        public void Start()
        {
            if (m_running)
            {
                return;
            }

            try
            {
                m_socket = new UdpClient();
                m_socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                m_socket.Client.Bind(new IPEndPoint(IPAddress.Any, DISCOVERY_PORT));
                m_socket.EnableBroadcast = true;

                m_running = true;

                m_listenThread = new Thread(listenLoop)
                {
                    IsBackground = true,
                    Name = "HarbourParty discovery listen"
                };

                m_beaconThread = new Thread(beaconLoop)
                {
                    IsBackground = true,
                    Name = "HarbourParty discovery beacon"
                };

                m_listenThread.Start();
                m_beaconThread.Start();
            }
            catch (Exception ex)
            {
                FaultReason = ex.Message;
                m_running = false;
            }
        }

        /// <summary>
        /// Starts or stops announcing this instance. Listening continues either way, so a peer still sees other
        /// parties while not advertising one of its own.
        /// </summary>
        public void SetAdvertising(bool advertising)
        {
            m_advertising = advertising;
        }

        private void beaconLoop()
        {
            while (m_running)
            {
                if (m_advertising)
                {
                    try
                    {
                        var payload = buildBeacon();

                        m_socket.Send(payload, payload.Length, new IPEndPoint(IPAddress.Broadcast, DISCOVERY_PORT));
                    }
                    catch (Exception ex)
                    {
                        FaultReason = ex.Message;
                    }
                }

                Thread.Sleep(BEACON_INTERVAL);
            }
        }

        private byte[] buildBeacon()
        {
            var writer = new WireWriter();

            writer.WriteInt32(unchecked((int)MAGIC));
            writer.WriteInt32(ProtocolConstants.PROTOCOL_VERSION);
            writer.WriteString(LocalPeerName);
            writer.WriteString(GameVersion);
            writer.WriteString(ModSetFingerprint);
            writer.WriteString(LocalPeerGuid);
            writer.WriteInt32(AdvertisedPort);

            return writer.ToArray();
        }

        private void listenLoop()
        {
            var any = new IPEndPoint(IPAddress.Any, 0);

            while (m_running)
            {
                try
                {
                    var datagram = m_socket.Receive(ref any);

                    handleBeacon(datagram, any);
                }
                catch (SocketException)
                {
                    // Socket closed during shutdown, or a transient receive error.
                    if (!m_running)
                    {
                        return;
                    }
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (Exception)
                {
                    // A malformed datagram must not kill discovery; ignore it and keep listening.
                }
            }
        }

        private void handleBeacon(byte[] datagram, IPEndPoint from)
        {
            var reader = new WireReader(datagram);

            if (unchecked((uint)reader.ReadInt32()) != MAGIC)
            {
                return;
            }

            if (reader.ReadInt32() != ProtocolConstants.PROTOCOL_VERSION)
            {
                return;
            }

            var party = new DiscoveredParty
            {
                PeerName = reader.ReadString(),
                GameVersion = reader.ReadString(),
                ModSetFingerprint = reader.ReadString(),
                PeerGuid = reader.ReadString(),
                Address = from.Address.ToString(),
                LastSeenUtc = DateTime.UtcNow
            };

            party.Port = reader.ReadInt32();

            // Broadcasts come back to the sender; keyed by guid rather than name or address so two instances on
            // one machine stay distinct while our own beacon is still filtered out.
            if (party.PeerGuid == LocalPeerGuid)
            {
                return;
            }

            lock (m_lock)
            {
                m_discovered[party.PeerGuid] = party;
            }
        }

        /// <summary>
        /// Everything heard from recently, oldest entries dropped.
        /// </summary>
        public List<DiscoveredParty> GetDiscovered()
        {
            var cutoff = DateTime.UtcNow - ENTRY_LIFETIME;
            var result = new List<DiscoveredParty>();

            lock (m_lock)
            {
                var expired = new List<string>();

                foreach (var entry in m_discovered)
                {
                    if (entry.Value.LastSeenUtc < cutoff)
                    {
                        expired.Add(entry.Key);
                    }
                    else
                    {
                        result.Add(entry.Value);
                    }
                }

                foreach (var key in expired)
                {
                    m_discovered.Remove(key);
                }
            }

            result.Sort((a, b) => string.CompareOrdinal(a.PeerName, b.PeerName));

            return result;
        }

        public void Dispose()
        {
            m_running = false;
            m_advertising = false;

            try
            {
                m_socket?.Close();
            }
            catch (Exception)
            {
                // Shutting down anyway.
            }

            m_socket = null;
        }
    }
}
