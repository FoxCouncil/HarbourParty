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

        private int m_frameCounter;
        private int m_turn;

        public PartySession Session => m_session;

        public int CommandsSent { get; private set; }

        public int CommandsReceived { get; private set; }

        /// <summary>Commands that could not be serialized. A non-zero value here means the wire format has a gap.</summary>
        public int CommandsDropped { get; private set; }

        public int Turn => m_turn;

        public PartyService(CommandSerializer serializer, IGameLoopEvents gameLoop, string gameVersion, string modSetFingerprint)
        {
            m_serializer = serializer;

            m_session.GameVersion = gameVersion;
            m_session.ModSetFingerprint = modSetFingerprint;

            gameLoop.InputUpdate.AddNonSaveable(this, onInputUpdate);

            // The tap already sees every processed command, so reuse it rather than adding a second subscription
            // to the saveable OnCommandProcessed event.
            CommandTap.OutboundSink = captureLocalCommand;
        }

        public void StartHost(int port)
        {
            m_turn = 0;
            m_session.StartHost(port);
        }

        public void StartClient(string address, int port)
        {
            m_turn = 0;
            m_session.StartClient(address, port);
        }

        public void Disconnect()
        {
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
            if (m_session.State != SessionState.Connected)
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

            if (m_session.State != SessionState.Connected)
            {
                return;
            }

            if (++m_frameCounter < FRAMES_PER_TURN)
            {
                return;
            }

            m_frameCounter = 0;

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

        private void drainInbound()
        {
            InboundCommands inbound;

            while ((inbound = m_session.TryTakeCommands()) != null)
            {
                CommandsReceived += inbound.Payloads.Count;

                foreach (var payload in inbound.Payloads)
                {
                    Log.Info($"CaptainParty: received {payload.Length} B command from peer #{inbound.OriginPeerId} for turn {inbound.Turn} (not applied yet).");
                }
            }
        }

        public void Shutdown()
        {
            CommandTap.OutboundSink = null;

            m_session.Shutdown("game closing");
        }
    }
}
