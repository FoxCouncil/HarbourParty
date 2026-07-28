// Harbour Party - a Captain of Industry mod.
// Copyright (c) 2023-2026 Fox. Licensed under COI-Open 1.0; see LICENSE.
// https://www.captain-of-industry.com/modding-policy

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace HarbourParty.Protocol
{
    /// <summary>
    /// One TCP connection to one peer, with a background reader.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Received messages are pushed onto a queue and never dispatched directly. The consumer drains that queue at
    /// a point of its own choosing. That is not incidental tidiness: touching simulation state from a socket
    /// thread would make the order of state changes depend on network timing, which is the exact thing lockstep
    /// exists to prevent. Keeping the socket thread dumb is what makes the sim deterministic.
    /// </para>
    /// <para>
    /// Sends are synchronous under a lock. Command batches are ~100 bytes and one per turn per peer, so the
    /// throughput that would justify an async send path does not exist here, and a lock is far easier to reason
    /// about.
    /// </para>
    /// </remarks>
    public sealed class PeerLink : IDisposable
    {
        private readonly TcpClient m_client;
        private readonly NetworkStream m_stream;
        private readonly Thread m_readThread;
        private readonly object m_sendLock = new object();
        private readonly ConcurrentQueue<object> m_inbound = new ConcurrentQueue<object>();

        private volatile bool m_running = true;
        private volatile string m_faultReason;

        /// <summary>Assigned by the host during the handshake. -1 until then.</summary>
        public int PeerId { get; set; } = -1;

        public string PeerName { get; set; }

        /// <summary>Identity learned during the handshake; matches the peer's discovery beacon.</summary>
        public string PeerGuid { get; set; }

        public string RemoteEndPoint { get; }

        /// <summary>Non-null once the link has failed; also the reason to show the player.</summary>
        public string FaultReason => m_faultReason;

        public bool IsConnected => m_running && m_faultReason == null;

        /// <summary>Why this link is being closed deliberately, e.g. a rejected handshake.</summary>
        public string ClosingReason { get; private set; }

        private DateTime m_closeAtUtc = DateTime.MaxValue;

        /// <summary>
        /// Marks the link for closure after a grace period, keeping the reason for the caller to report.
        /// </summary>
        /// <remarks>
        /// The delay matters: disposing a socket immediately after writing a rejection tends to discard the
        /// unsent bytes, so the peer sees "connection closed" instead of the reason it was turned away. Letting
        /// the write drain first is the difference between a usable error message and a mystery.
        /// </remarks>
        public void ScheduleClose(string reason, TimeSpan delay)
        {
            ClosingReason = reason;
            IsClosing = true;
            m_closeAtUtc = DateTime.UtcNow + delay;
        }

        /// <summary>Whether a deliberate close is pending, regardless of whether it carries a reason to show.</summary>
        public bool IsClosing { get; private set; }

        public bool IsCloseDue => DateTime.UtcNow >= m_closeAtUtc;

        public PeerLink(TcpClient client)
        {
            m_client = client;

            // Command batches are latency-sensitive and tiny, which is the worst case for Nagle's algorithm:
            // it would sit on a turn's commands waiting for more data that is not coming.
            m_client.NoDelay = true;

            m_stream = client.GetStream();
            RemoteEndPoint = client.Client.RemoteEndPoint?.ToString() ?? "unknown";

            m_readThread = new Thread(readLoop)
            {
                IsBackground = true,
                Name = $"HarbourParty read {RemoteEndPoint}"
            };

            m_readThread.Start();
        }

        public void Send(byte[] frame)
        {
            if (!m_running)
            {
                return;
            }

            try
            {
                lock (m_sendLock)
                {
                    Wire.WriteFrame(m_stream, frame);
                }
            }
            catch (Exception ex)
            {
                fault($"send failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Takes the next received message, or null when nothing is pending. Call this from whichever thread owns
        /// the game state.
        /// </summary>
        public object TryDequeue()
        {
            return m_inbound.TryDequeue(out var message) ? message : null;
        }

        private void readLoop()
        {
            try
            {
                while (m_running)
                {
                    var frame = Wire.ReadFrame(m_stream);

                    if (frame == null)
                    {
                        fault("peer closed the connection");

                        return;
                    }

                    // Decode here rather than on the consumer's thread: a malformed frame then faults this link
                    // instead of throwing inside the simulation.
                    m_inbound.Enqueue(MessageCodec.Decode(frame));
                }
            }
            catch (ObjectDisposedException)
            {
                // Expected during Dispose; not a fault worth reporting.
            }
            catch (IOException ex)
            {
                fault($"connection lost: {ex.Message}");
            }
            catch (Exception ex)
            {
                fault($"protocol error: {ex.Message}");
            }
        }

        private void fault(string reason)
        {
            // Keep the first reason: later failures are usually consequences of it, and the first one is the
            // informative one.
            if (m_faultReason == null)
            {
                m_faultReason = reason;
            }

            m_running = false;
        }

        public void Dispose()
        {
            m_running = false;

            try
            {
                m_stream?.Dispose();
                m_client?.Close();
            }
            catch (Exception)
            {
                // Nothing useful to do while tearing down.
            }
        }
    }
}
