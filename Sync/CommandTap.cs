using System;
using System.Collections.Generic;
using System.Text;
using Mafi;
using Mafi.Core.Input;
using Mafi.Serialization;

namespace CaptainParty.Sync
{
    /// <summary>
    /// Read-only diagnostic tap on the command bus. Changes no game state.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This exists to answer the two questions lockstep hinges on, using the real game rather than guesswork:
    /// which command types actually flow through the bus during play, and which of them survive a serialization
    /// round-trip. Per-type rather than per-command, because the bus is busy and a line per command would be
    /// unreadable.
    /// </para>
    /// <para>
    /// Subscribing to <see cref="IInputScheduler.OnCommandProcessed"/> puts this object into the save file:
    /// <c>IEvent&lt;T&gt;</c> persists its subscriber list so event wiring survives a load, which means the owner
    /// must be serializable or saving throws. Hence <see cref="GenerateSerializer"/>, and hence all state living
    /// in statics: the generated serializer creates the instance empty and assigns fields by reflection, so an
    /// instance with no fields is trivially round-trippable and can never fail a save. Statics are not part of
    /// the save, so the stats are per-process, which is exactly right for a diagnostic.
    /// </para>
    /// <para>
    /// The session service in the later slices holds real game state and will need a properly designed
    /// serializer instead of this trick.
    /// </para>
    /// </remarks>
    [GenerateSerializer]
    public sealed partial class CommandTap
    {
        /// <summary>
        /// Written by hand, not generated.
        /// </summary>
        /// <remarks>
        /// <see cref="GenerateSerializer"/> is a build-time generator inside the game's own build: every class
        /// marked with it ships with these two static methods already emitted. A mod built with a plain compiler
        /// gets no such generation, so the attribute alone leaves the type unserializable and every save fails
        /// with "Failed to create generic serializer". Since this class deliberately keeps all state in statics,
        /// there is nothing to write and nothing to restore.
        /// </remarks>
        public static void Serialize(CommandTap value, BlobWriter writer)
        {
        }

        public static CommandTap Deserialize(BlobReader reader)
        {
            return new CommandTap();
        }

        private sealed class CmdTypeStats
        {
            public int Count;
            public bool AffectsSaveState;
            public bool RoundTripped;
            public int SerializedBytes;
            public string Failure;
        }

        private static readonly Dictionary<string, CmdTypeStats> s_statsByType = new Dictionary<string, CmdTypeStats>();

        private static CommandSerializer s_serializer;
        private static int s_totalCommands;
        private static int s_saveAffectingCommands;

        /// <summary>
        /// Where processed commands are forwarded for networking, when a session is running.
        /// </summary>
        /// <remarks>
        /// Routing through the tap rather than adding a second subscriber avoids putting another object into the
        /// save file: <see cref="IInputScheduler.OnCommandProcessed"/> is a saveable event, and this class is
        /// already shaped to survive that. Invoked on the simulation thread.
        /// </remarks>
        public static Action<IInputCommand> OutboundSink;

        /// <summary>
        /// Attaches a tap to the command bus. Safe to call again after a load; the previous instance's
        /// subscription is restored from the save and the accumulated stats carry on.
        /// </summary>
        public static void Attach(IInputScheduler scheduler, CommandSerializer serializer)
        {
            s_serializer = serializer;

            var tap = new CommandTap();

            scheduler.OnCommandProcessed.Add(tap, tap.onCommandProcessed);

            Log.Info("CaptainParty: command tap attached to the input scheduler.");
        }

        private void onCommandProcessed(IInputCommand cmd)
        {
            if (cmd == null || s_serializer == null)
            {
                return;
            }

            try
            {
                record(cmd);

                OutboundSink?.Invoke(cmd);
            }
            catch (Exception ex)
            {
                // A diagnostic must never be the reason the sim dies.
                Log.Warning($"CaptainParty: command tap failed on {cmd.GetType().Name}: {ex}");
            }
        }

        private static void record(IInputCommand cmd)
        {
            // Verification commands are injected by the game's own determinism checks, not by a player, so they
            // must never be mirrored to a peer. Counting them would only skew the picture.
            if (cmd.IsVerificationCmd)
            {
                return;
            }

            ++s_totalCommands;

            if (cmd.AffectsSaveState)
            {
                ++s_saveAffectingCommands;
            }

            var typeName = cmd.GetType().FullName;

            if (s_statsByType.TryGetValue(typeName, out var stats))
            {
                ++stats.Count;

                return;
            }

            // First sighting of this command type: probe it once and remember the verdict.
            stats = new CmdTypeStats
            {
                Count = 1,
                AffectsSaveState = cmd.AffectsSaveState
            };

            probeRoundTrip(cmd, stats);

            s_statsByType.Add(typeName, stats);

            var verdict = stats.RoundTripped ? $"{stats.SerializedBytes} B" : $"FAILED ({stats.Failure})";

            Log.Info($"CaptainParty: cmd {cmd.GetType().Name} step={cmd.ProcessedAtStep} affectsSave={cmd.AffectsSaveState} roundTrip={verdict}");
        }

        /// <summary>
        /// Serializes a clone and reads it straight back. The clone drops the result, which is what a peer would
        /// receive: results are produced by executing the command locally, not shipped over the wire.
        /// </summary>
        private static void probeRoundTrip(IInputCommand cmd, CmdTypeStats stats)
        {
            try
            {
                var toSend = cmd.ShallowCloneWithoutResult();
                var bytes = s_serializer.Serialize(toSend);
                var received = s_serializer.Deserialize(bytes);

                if (received == null)
                {
                    stats.Failure = "deserialized to null";

                    return;
                }

                if (received.GetType() != cmd.GetType())
                {
                    stats.Failure = $"type changed to {received.GetType().Name}";

                    return;
                }

                stats.RoundTripped = true;
                stats.SerializedBytes = bytes.Length;
            }
            catch (Exception ex)
            {
                stats.Failure = $"{ex.GetType().Name}: {ex.Message}";
            }
        }

        /// <summary>
        /// Dumps everything seen so far in this process.
        /// </summary>
        public static string BuildReport()
        {
            var report = new StringBuilder();

            report.AppendLine($"CaptainParty command tap: {s_totalCommands} commands, {s_saveAffectingCommands} save-affecting, {s_statsByType.Count} distinct types.");

            var failures = 0;

            foreach (var entry in s_statsByType)
            {
                var stats = entry.Value;

                if (!stats.RoundTripped)
                {
                    ++failures;
                }

                var verdict = stats.RoundTripped ? $"ok {stats.SerializedBytes} B" : $"FAILED {stats.Failure}";

                report.AppendLine($"  {entry.Key}  x{stats.Count}  affectsSave={stats.AffectsSaveState}  {verdict}");
            }

            report.AppendLine($"Round-trip failures: {failures} of {s_statsByType.Count} types.");

            return report.ToString();
        }
    }
}
