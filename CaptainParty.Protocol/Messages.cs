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

        /// <summary>A shipment of goods sent to a partner.</summary>
        TradeOffer = 3,

        /// <summary>Confirms what a partner did with a shipment.</summary>
        TradeResult = 4,

        /// <summary>The full list of what a captain currently wants.</summary>
        Requests = 8,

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
        public const int PROTOCOL_VERSION = 2;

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
    /// Goods sent from one captain to another.
    /// </summary>
    /// <remarks>
    /// The product is identified by its prototype id string rather than an index, so it stays meaningful across
    /// different mod sets and game versions: an unknown id is a clean "I cannot accept that" instead of silently
    /// resolving to whatever happens to sit at that index on the other machine.
    /// </remarks>
    public sealed class TradeOfferMessage
    {
        /// <summary>Lets the sender match a result back to the shipment it belongs to.</summary>
        public int OfferId;

        public TradeKind Kind;

        public string ProductId;
        public int Quantity;
        public string SenderName;

        public byte[] Serialize()
        {
            var writer = new WireWriter();

            writer.WriteByte((byte)MessageType.TradeOffer);
            writer.WriteInt32(OfferId);
            writer.WriteByte((byte)Kind);
            writer.WriteString(ProductId);
            writer.WriteInt32(Quantity);
            writer.WriteString(SenderName);

            return writer.ToArray();
        }

        public static TradeOfferMessage Deserialize(WireReader reader)
        {
            return new TradeOfferMessage
            {
                OfferId = reader.ReadInt32(),
                Kind = (TradeKind)reader.ReadByte(),
                ProductId = reader.ReadString(),
                Quantity = reader.ReadInt32(),
                SenderName = reader.ReadString()
            };
        }
    }

    /// <summary>
    /// What the receiving captain managed to do with a shipment.
    /// </summary>
    /// <remarks>
    /// Partial acceptance is normal rather than an error: the receiver may not have room for everything. Telling
    /// the sender exactly how much landed is what lets the remainder be returned instead of quietly vanishing.
    /// </remarks>
    public sealed class TradeResultMessage
    {
        public int OfferId;
        public int QuantityAccepted;
        public string Message;

        public byte[] Serialize()
        {
            var writer = new WireWriter();

            writer.WriteByte((byte)MessageType.TradeResult);
            writer.WriteInt32(OfferId);
            writer.WriteInt32(QuantityAccepted);
            writer.WriteString(Message);

            return writer.ToArray();
        }

        public static TradeResultMessage Deserialize(WireReader reader)
        {
            return new TradeResultMessage
            {
                OfferId = reader.ReadInt32(),
                QuantityAccepted = reader.ReadInt32(),
                Message = reader.ReadString()
            };
        }
    }

    /// <summary>
    /// What sort of thing is being moved.
    /// </summary>
    /// <remarks>
    /// Unity and population are not products - they have no prototype and never sit in a storage - so they
    /// cannot ride the product path. Tagging every line and offer with a kind keeps one message shape while
    /// letting each side apply the right one.
    /// </remarks>
    public enum TradeKind : byte
    {
        Product = 0,

        /// <summary>Unity points. A network effect between captains, so it moves instantly.</summary>
        Unity = 1,

        /// <summary>People, carried by ship like any other cargo.</summary>
        Population = 2
    }

    /// <summary>One line on a captain's want list.</summary>
    public sealed class RequestLine
    {
        public TradeKind Kind;

        /// <summary>Prototype id for <see cref="TradeKind.Product"/>; empty otherwise.</summary>
        public string ProductId;

        public int Quantity;
    }

    /// <summary>
    /// A captain's complete want list.
    /// </summary>
    /// <remarks>
    /// Sent whole rather than as add/remove deltas, and re-sent on every change and on connect. A want list is a
    /// handful of lines, so replacing it outright costs nothing and removes any chance of two captains disagreeing
    /// about the list because a delta went missing.
    /// </remarks>
    public sealed class RequestsMessage
    {
        public string CaptainName;
        public List<RequestLine> Lines = new List<RequestLine>();

        public byte[] Serialize()
        {
            var writer = new WireWriter();

            writer.WriteByte((byte)MessageType.Requests);
            writer.WriteString(CaptainName);
            writer.WriteInt32(Lines.Count);

            foreach (var line in Lines)
            {
                writer.WriteByte((byte)line.Kind);
                writer.WriteString(line.ProductId);
                writer.WriteInt32(line.Quantity);
            }

            return writer.ToArray();
        }

        public static RequestsMessage Deserialize(WireReader reader)
        {
            var message = new RequestsMessage
            {
                CaptainName = reader.ReadString()
            };

            var count = reader.ReadInt32();

            for (var i = 0; i < count; ++i)
            {
                message.Lines.Add(new RequestLine
                {
                    Kind = (TradeKind)reader.ReadByte(),
                    ProductId = reader.ReadString(),
                    Quantity = reader.ReadInt32()
                });
            }

            return message;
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

                case MessageType.TradeOffer:
                {
                    return TradeOfferMessage.Deserialize(reader);
                }

                case MessageType.TradeResult:
                {
                    return TradeResultMessage.Deserialize(reader);
                }

                case MessageType.Requests:
                {
                    return RequestsMessage.Deserialize(reader);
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
