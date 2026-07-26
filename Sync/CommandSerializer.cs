using System.IO;
using Mafi.Collections.ImmutableCollections;
using Mafi.Core.Game;
using Mafi.Core.Input;
using Mafi.Core.Prototypes;
using Mafi.Serialization;

namespace CaptainParty.Sync
{
    /// <summary>
    /// Turns an <see cref="IInputCommand"/> into bytes and back using the game's own blob serializer.
    /// </summary>
    /// <remarks>
    /// Commands are written with <see cref="BlobWriter.WriteGeneric{T}"/>, which tags the concrete type, so a
    /// single call handles the whole command hierarchy polymorphically. The special serializers are what let a
    /// command carry prototype references: <see cref="ProtosSerializerFactory"/> writes them as proto IDs and
    /// resolves them back through the <see cref="ProtosDb"/> on the far side. Both peers load identical protos,
    /// so those IDs mean the same thing on both ends.
    /// </remarks>
    public sealed class CommandSerializer
    {
        /// <summary>
        /// Save version handed to <see cref="BlobReader"/>. Version-conditional serializers branch on this, so
        /// both ends must agree. Peers are required to run an identical game build for lockstep anyway, so a
        /// fixed value is sufficient; it only needs to be at or above
        /// <see cref="Mafi.Core.SaveGame.MapSerializer.MIN_COMPATIBLE_SAVE_VERSION"/>.
        /// </summary>
        private const int WIRE_SAVE_VERSION = 1000;

        private readonly ImmutableArray<ISpecialSerializerFactory> m_specialSerializers;

        public CommandSerializer(SpecialSerializerFactories factories)
        {
            m_specialSerializers = factories.SpecialSerializersForGame;
        }

        /// <summary>
        /// Writes the given command to a fresh byte array. Each command gets its own writer, so every message is
        /// self-contained (no shared object/type back-reference tables spanning messages).
        /// </summary>
        public byte[] Serialize(IInputCommand cmd)
        {
            using (var stream = new MemoryStream())
            {
                var writer = new BlobWriter(stream, m_specialSerializers);
                writer.WriteGeneric(cmd);
                writer.Flush();

                return stream.ToArray();
            }
        }

        public IInputCommand Deserialize(byte[] bytes)
        {
            using (var stream = new MemoryStream(bytes))
            {
                var reader = new BlobReader(stream, WIRE_SAVE_VERSION, m_specialSerializers);

                return reader.ReadGenericAs<IInputCommand>();
            }
        }
    }
}
