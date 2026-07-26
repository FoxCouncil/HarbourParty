using System;
using System.Collections.Generic;

namespace CaptainParty.Protocol
{
    public enum MessageType : byte
    {
        /// <summary>First thing a joining peer sends. Carries the compatibility fields.</summary>
        Hello = 1,

        /// <summary>Host's answer to <see cref="Hello"/>: accepted (with an assigned peer id) or rejected.</summary>
        Welcome = 2,

        /// <summary>Commands a peer produced during one lockstep turn.</summary>
        Commands = 3,

        /// <summary>"That is all of my commands for this turn." Sent every turn, even when there are none.</summary>
        TurnEnd = 4,

        /// <summary>Round-trip probe, used to measure latency and to notice a dead peer.</summary>
        Ping = 5,

        Pong = 6,

        /// <summary>Voluntary disconnect, so the other side can distinguish a quit from a crash.</summary>
        Bye = 7
    }

    /// <summary>
    /// Values both ends must agree on before a session can mean anything.
    /// </summary>
    public static class ProtocolConstants
    {
        /// <summary>
        /// Bumped whenever the wire format changes in a way that would make an older peer misread a message.
        /// Checked during the handshake so a mismatch is a clean rejection rather than a mysterious desync.
        /// </summary>
        public const int PROTOCOL_VERSION = 1;

        public const int DEFAULT_PORT = 27960;
    }

    /// <summary>
    /// Handshake request. The three compatibility fields exist because lockstep only works when both peers run an
    /// identical simulation: a different game build or mod set will drift apart within seconds, and diagnosing
    /// that after the fact is miserable compared to refusing the connection up front.
    /// </summary>
    public sealed class HelloMessage
    {
        public int ProtocolVersion;
        public string PeerName;
        public string GameVersion;

        /// <summary>Identifies the active mod set. Any difference means the two sims are not the same program.</summary>
        public string ModSetFingerprint;

        /// <summary>
        /// Stable per-run identity. In a mesh both peers discover each other simultaneously and would each dial
        /// the other, so this is what lets them agree on a single link and drop the duplicate.
        /// </summary>
        public string PeerGuid;

        public byte[] Serialize()
        {
            var writer = new WireWriter();

            writer.WriteByte((byte)MessageType.Hello);
            writer.WriteInt32(ProtocolVersion);
            writer.WriteString(PeerName);
            writer.WriteString(GameVersion);
            writer.WriteString(ModSetFingerprint);
            writer.WriteString(PeerGuid);

            return writer.ToArray();
        }

        public static HelloMessage Deserialize(WireReader reader)
        {
            return new HelloMessage
            {
                ProtocolVersion = reader.ReadInt32(),
                PeerName = reader.ReadString(),
                GameVersion = reader.ReadString(),
                ModSetFingerprint = reader.ReadString(),
                PeerGuid = reader.ReadString()
            };
        }
    }

    public sealed class WelcomeMessage
    {
        public bool Accepted;

        /// <summary>Populated only when rejected, so the joining peer can show a real reason.</summary>
        public string RejectReason;

        public int AssignedPeerId;

        /// <summary>The accepting peer's own identity, so the dialler learns who it reached.</summary>
        public string PeerGuid;

        public string PeerName;

        /// <summary>
        /// Turn the joining peer should start scheduling its own commands into. The host picks this far enough
        /// ahead that the client's first batch cannot arrive already late.
        /// </summary>
        public int StartTurn;

        public byte[] Serialize()
        {
            var writer = new WireWriter();

            writer.WriteByte((byte)MessageType.Welcome);
            writer.WriteByte(Accepted ? (byte)1 : (byte)0);
            writer.WriteString(RejectReason);
            writer.WriteInt32(AssignedPeerId);
            writer.WriteString(PeerGuid);
            writer.WriteString(PeerName);
            writer.WriteInt32(StartTurn);

            return writer.ToArray();
        }

        public static WelcomeMessage Deserialize(WireReader reader)
        {
            return new WelcomeMessage
            {
                Accepted = reader.ReadByte() != 0,
                RejectReason = reader.ReadString(),
                AssignedPeerId = reader.ReadInt32(),
                PeerGuid = reader.ReadString(),
                PeerName = reader.ReadString(),
                StartTurn = reader.ReadInt32()
            };
        }
    }

    /// <summary>
    /// A peer's commands for one turn.
    /// </summary>
    /// <remarks>
    /// Payloads are opaque here on purpose. This assembly has no idea what a Captain of Industry command is, which
    /// is precisely what lets the test peer relay and inspect traffic without linking the game.
    /// </remarks>
    public sealed class CommandsMessage
    {
        public int Turn;
        public int OriginPeerId;
        public List<byte[]> Payloads = new List<byte[]>();

        public byte[] Serialize()
        {
            var writer = new WireWriter();

            writer.WriteByte((byte)MessageType.Commands);
            writer.WriteInt32(Turn);
            writer.WriteInt32(OriginPeerId);
            writer.WriteInt32(Payloads.Count);

            foreach (var payload in Payloads)
            {
                writer.WriteBytes(payload);
            }

            return writer.ToArray();
        }

        public static CommandsMessage Deserialize(WireReader reader)
        {
            var message = new CommandsMessage
            {
                Turn = reader.ReadInt32(),
                OriginPeerId = reader.ReadInt32()
            };

            var count = reader.ReadInt32();

            for (var i = 0; i < count; ++i)
            {
                message.Payloads.Add(reader.ReadBytes());
            }

            return message;
        }
    }

    /// <summary>
    /// Marks a peer as done issuing commands for a turn.
    /// </summary>
    /// <remarks>
    /// This is the heart of lockstep. A peer may not advance past turn N until every peer has declared turn N
    /// finished, because a command arriving after the turn was simulated would apply at a different step on
    /// different machines, which is a desync. Sent unconditionally, including for empty turns, since "no commands"
    /// and "commands not arrived yet" have to be distinguishable.
    /// </remarks>
    public sealed class TurnEndMessage
    {
        public int Turn;
        public int PeerId;

        /// <summary>
        /// Hash of the sender's simulation state, or 0 when not computed this turn. Comparing these is how a
        /// desync gets caught near the turn that caused it instead of minutes later.
        /// </summary>
        public long StateHash;

        public byte[] Serialize()
        {
            var writer = new WireWriter();

            writer.WriteByte((byte)MessageType.TurnEnd);
            writer.WriteInt32(Turn);
            writer.WriteInt32(PeerId);
            writer.WriteInt64(StateHash);

            return writer.ToArray();
        }

        public static TurnEndMessage Deserialize(WireReader reader)
        {
            return new TurnEndMessage
            {
                Turn = reader.ReadInt32(),
                PeerId = reader.ReadInt32(),
                StateHash = reader.ReadInt64()
            };
        }
    }

    public sealed class PingMessage
    {
        public long SentTicks;
        public bool IsReply;

        public byte[] Serialize()
        {
            var writer = new WireWriter();

            writer.WriteByte(IsReply ? (byte)MessageType.Pong : (byte)MessageType.Ping);
            writer.WriteInt64(SentTicks);

            return writer.ToArray();
        }

        public static PingMessage Deserialize(WireReader reader, bool isReply)
        {
            return new PingMessage
            {
                SentTicks = reader.ReadInt64(),
                IsReply = isReply
            };
        }
    }

    public sealed class ByeMessage
    {
        public string Reason;

        public byte[] Serialize()
        {
            var writer = new WireWriter();

            writer.WriteByte((byte)MessageType.Bye);
            writer.WriteString(Reason);

            return writer.ToArray();
        }

        public static ByeMessage Deserialize(WireReader reader)
        {
            return new ByeMessage
            {
                Reason = reader.ReadString()
            };
        }
    }

    /// <summary>
    /// Reads the type tag off a frame and dispatches to the right message parser.
    /// </summary>
    public static class MessageCodec
    {
        public static object Decode(byte[] frame)
        {
            var reader = new WireReader(frame);
            var type = (MessageType)reader.ReadByte();

            switch (type)
            {
                case MessageType.Hello:
                {
                    return HelloMessage.Deserialize(reader);
                }

                case MessageType.Welcome:
                {
                    return WelcomeMessage.Deserialize(reader);
                }

                case MessageType.Commands:
                {
                    return CommandsMessage.Deserialize(reader);
                }

                case MessageType.TurnEnd:
                {
                    return TurnEndMessage.Deserialize(reader);
                }

                case MessageType.Ping:
                {
                    return PingMessage.Deserialize(reader, false);
                }

                case MessageType.Pong:
                {
                    return PingMessage.Deserialize(reader, true);
                }

                case MessageType.Bye:
                {
                    return ByeMessage.Deserialize(reader);
                }

                default:
                {
                    throw new NotSupportedException($"Unknown message type {(byte)type}.");
                }
            }
        }
    }
}
