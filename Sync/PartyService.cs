using System;
using System.Collections.Generic;
using CaptainParty.Protocol;
using Mafi;
using Mafi.Core;
using Mafi.Core.GameLoop;
using Mafi.Core.Input;

namespace CaptainParty.Sync
{
    /// <summary>
    /// Bridges the game's command bus to a <see cref="PartySession"/>: captures local commands, ships them to
    /// peers, and drains what arrives back.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Hooks <see cref="IGameLoopEvents"/> rather than <see cref="Mafi.Core.Simulation.ISimLoopEvents"/> because
    /// every game-loop event is an <c>IEventNonSaveable</c>. Sim-loop events like <c>Update</c> and <c>Sync</c>
    /// are saveable, and subscribing to one would force this whole object into the save file.
    /// </para>
    /// <para>
    /// Threading: commands are captured on the simulation thread and flushed on the main thread, so the outbound
    /// buffer is guarded by a lock. Nothing here applies a received command yet - inbound traffic is counted and
    /// logged only. Applying remote commands is what actually requires the lockstep turn barrier, and doing it
    /// before that exists would produce divergence rather than multiplayer.
    /// </para>
    /// </remarks>
    public sealed class PartyService
    {
        /// <summary>
        /// Frames between outbound flushes. At ~60 FPS this is roughly five turns a second: frequent enough that
        /// a build action reaches a peer promptly, rare enough that we are not sending an empty turn every frame.
        /// </summary>
        private const int FRAMES_PER_TURN = 12;

        private readonly PartySession m_session = new PartySession();
        private readonly CommandSerializer m_serializer;
        private readonly object m_outboundLock = new object();
        private readonly List<byte[]> m_outbound = new List<byte[]>();

        private readonly IInputScheduler m_inputScheduler;

        private int m_frameCounter;
        private int m_turn;

        /// <summary>
        /// Set while a partner's command is being scheduled, so the tap does not treat it as locally authored and
        /// bounce it back to the sender.
        /// </summary>
        private volatile bool m_applyingRemote;

        private readonly LanDiscovery m_discovery = new LanDiscovery();

        public PartySession Session => m_session;

        public LanDiscovery Discovery => m_discovery;

        public string GameVersion { get; }

        public string ModSetFingerprint { get; }

        public int CommandsSent { get; private set; }

        public int CommandsReceived { get; private set; }

        /// <summary>Commands that could not be serialized. A non-zero value here means the wire format has a gap.</summary>
        public int CommandsDropped { get; private set; }

        /// <summary>Commands received but not applicable. Non-zero means partners are diverging from us.</summary>
        public int CommandsRejected { get; private set; }

        public int Turn => m_turn;

        public PartyService(CommandSerializer serializer, IInputScheduler inputScheduler, IGameLoopEvents gameLoop, string gameVersion, string modSetFingerprint)
        {
            m_serializer = serializer;
            m_inputScheduler = inputScheduler;

            GameVersion = gameVersion;
            ModSetFingerprint = modSetFingerprint;

            m_session.GameVersion = gameVersion;
            m_session.ModSetFingerprint = modSetFingerprint;

            m_discovery.GameVersion = gameVersion;
            m_discovery.ModSetFingerprint = modSetFingerprint;
            m_discovery.LocalPeerName = m_session.LocalPeerName;

            gameLoop.InputUpdate.AddNonSaveable(this, onInputUpdate);

            // Opened straight away: there is no host or join step, so a party that is not already listening and
            // announcing can never become anybody's partner.
            Start();

            // The tap already sees every processed command, so reuse it rather than adding a second subscription
            // to the saveable OnCommandProcessed event.
            CommandTap.OutboundSink = captureLocalCommand;
        }

        /// <summary>
        /// Opens the party: start listening and start announcing. Everything after this is automatic.
        /// </summary>
        public void Start()
        {
            m_turn = 0;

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
                Log.Warning($"CaptainParty: discovery unavailable ({m_discovery.FaultReason}); partners will not be found automatically.");
            }

            Log.Info($"CaptainParty: listening on {m_session.BoundPort}, announcing on the local network.");
        }

        /// <summary>
        /// Connects to any compatible party found on the network.
        /// </summary>
        /// <remarks>
        /// Both peers discover each other at the same time, so without a tie-break they would each dial the other
        /// and end up with two links for one partnership. Comparing the two identities and letting only the lower
        /// one dial makes the choice without any negotiation.
        /// </remarks>
        private void pairWithDiscoveredParties()
        {
            foreach (var party in m_discovery.GetDiscovered())
            {
                if (!party.IsCompatible(GameVersion, ModSetFingerprint))
                {
                    continue;
                }

                if (m_session.HasPeer(party.PeerGuid))
                {
                    continue;
                }

                if (string.CompareOrdinal(m_session.LocalPeerGuid, party.PeerGuid) >= 0)
                {
                    // The other side dials us.
                    continue;
                }

                Log.Info($"CaptainParty: found {party.PeerName} at {party.Address}:{party.Port}, connecting.");

                m_session.ConnectTo(party.Address, party.Port, party.PeerGuid);
            }
        }

        public void Disconnect()
        {
            m_discovery.SetAdvertising(false);
            m_session.Shutdown("left the party");

            lock (m_outboundLock)
            {
                m_outbound.Clear();
            }
        }

        /// <summary>
        /// Called on the simulation thread for every command the local player produced.
        /// </summary>
        private void captureLocalCommand(IInputCommand cmd)
        {
            if (m_session.State != SessionState.Connected || m_applyingRemote)
            {
                return;
            }

            // Only save-affecting commands can cause divergence; things like pausing are local presentation.
            if (!cmd.AffectsSaveState || cmd.IsVerificationCmd)
            {
                return;
            }

            try
            {
                var payload = m_serializer.Serialize(cmd.ShallowCloneWithoutResult());

                lock (m_outboundLock)
                {
                    m_outbound.Add(payload);
                }
            }
            catch (Exception ex)
            {
                ++CommandsDropped;

                Log.Warning($"CaptainParty: could not serialize {cmd.GetType().Name} for the network: {ex.Message}");
            }
        }

        private void onInputUpdate(GameTime time)
        {
            m_session.Poll();

            drainInbound();

            if (++m_frameCounter < FRAMES_PER_TURN)
            {
                return;
            }

            m_frameCounter = 0;

            // Rechecked on the same cadence as turns rather than every frame: discovery beacons only arrive about
            // once a second, so a faster scan would just burn work.
            pairWithDiscoveredParties();

            if (m_session.State != SessionState.Connected)
            {
                return;
            }

            flushOutbound();
        }

        private void flushOutbound()
        {
            List<byte[]> batch;

            lock (m_outboundLock)
            {
                batch = new List<byte[]>(m_outbound);
                m_outbound.Clear();
            }

            m_session.SendCommands(m_turn, batch);

            // Sent even when the batch is empty: peers must be able to tell "nothing happened this turn" apart
            // from "the turn has not arrived yet", or the barrier can never advance.
            m_session.SendTurnEnd(m_turn, 0);

            CommandsSent += batch.Count;

            ++m_turn;
        }

        /// <summary>
        /// Applies what partners sent us.
        /// </summary>
        /// <remarks>
        /// Commands are scheduled through the game's own <see cref="IInputScheduler"/>, exactly as if the local
        /// player had issued them, so they run inside the simulation at a command-processing point rather than
        /// being poked into game state from outside.
        /// <para>
        /// Known gap: they are applied on arrival rather than at an agreed turn. Both peers therefore run the
        /// same commands but not necessarily at the same sim step, which will drift. Closing that is what the
        /// turn barrier in <see cref="PartySession.AllPeersEndedTurn"/> is for; nothing consumes it yet.
        /// </para>
        /// </remarks>
        private void drainInbound()
        {
            InboundCommands inbound;

            while ((inbound = m_session.TryTakeCommands()) != null)
            {
                foreach (var payload in inbound.Payloads)
                {
                    applyRemoteCommand(payload, inbound);
                }
            }
        }

        private void applyRemoteCommand(byte[] payload, InboundCommands inbound)
        {
            try
            {
                var cmd = m_serializer.Deserialize(payload);

                if (cmd == null)
                {
                    ++CommandsRejected;

                    return;
                }

                // Guard against a loop: a command we apply is processed locally, which the tap sees, which would
                // send it straight back out to the partner that sent it.
                m_applyingRemote = true;

                try
                {
                    m_inputScheduler.ScheduleInputCmd(cmd);
                }
                finally
                {
                    m_applyingRemote = false;
                }

                ++CommandsReceived;

                Log.Info($"CaptainParty: applied {cmd.GetType().Name} ({payload.Length} B) from peer #{inbound.OriginPeerId}.");
            }
            catch (Exception ex)
            {
                ++CommandsRejected;

                Log.Warning($"CaptainParty: could not apply a {payload.Length} B command from peer #{inbound.OriginPeerId}: {ex.Message}");
            }
        }

        public void Shutdown()
        {
            CommandTap.OutboundSink = null;

            m_session.Shutdown("game closing");
        }
    }
}
