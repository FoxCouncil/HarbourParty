using System;
using System.Collections.Generic;
using System.Threading;
using CaptainParty.Protocol;

namespace CaptainParty.TestPeer
{
    /// <summary>
    /// A stand-in party member: speaks the protocol, but has no simulation behind it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This exists so the transport, handshake, relay and turn barrier can be exercised without launching two
    /// copies of Captain of Industry, which turns a multi-minute test into a couple of seconds.
    /// </para>
    /// <para>
    /// What it can prove: framing, handshake and rejection, per-turn exchange, relaying, and that the turn barrier
    /// blocks when a peer stops reporting. What it explicitly cannot prove: determinism. It has no sim, so the
    /// state hashes it sends are synthetic and agreement between them means nothing. Catching real desyncs needs
    /// two actual games.
    /// </para>
    /// </remarks>
    public static class Program
    {
        private const int TURN_INTERVAL_MS = 200;

        public static int Main(string[] args)
        {
            var options = TestPeerOptions.Parse(args);

            if (options == null)
            {
                printUsage();

                return 1;
            }

            var session = new PartySession
            {
                LocalPeerName = options.Name,
                GameVersion = options.GameVersion,
                ModSetFingerprint = options.ModSetFingerprint
            };

            var discovery = new LanDiscovery
            {
                LocalPeerName = options.Name,
                LocalPeerGuid = session.LocalPeerGuid,
                GameVersion = options.GameVersion,
                ModSetFingerprint = options.ModSetFingerprint
            };

            session.Start(options.Port);

            if (session.State == SessionState.Faulted)
            {
                Console.WriteLine($"[session] {session.StatusMessage}");

                return 1;
            }

            if (options.Wants.Count > 0)
            {
                // Published before anyone connects: PartySession re-sends the stored list to each new partner,
                // so a friend joining later still sees what this peer needs.
                var requests = new RequestsMessage { CaptainName = options.Name };

                foreach (var want in options.Wants)
                {
                    // Zero means "any amount" - needs do not carry quantities.
                    requests.Lines.Add(new RequestLine { ProductId = want, Quantity = 0 });
                }

                session.PublishRequests(requests);

                Console.WriteLine($"Advertising needs: {string.Join(", ", options.Wants)}");
            }

            discovery.AdvertisedPort = session.BoundPort;
            discovery.Start();
            discovery.SetAdvertising(true);

            Console.WriteLine($"'{options.Name}' listening on {session.BoundPort}, announcing on the local network.");
            Console.WriteLine($"Waiting for a Captain Party with game '{options.GameVersion}' and mods '{options.ModSetFingerprint}'.");

            var cancelled = false;

            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cancelled = true;
            };

            run(session, discovery, options, () => cancelled);

            discovery.Dispose();
            session.Shutdown("test peer exiting");

            Console.WriteLine("Stopped.");

            return 0;
        }

        private static void run(PartySession session, LanDiscovery discovery, TestPeerOptions options, Func<bool> isCancelled)
        {
            var turn = 0;
            var lastStatus = string.Empty;
            var totalReceived = 0;
            var totalSent = 0;
            var announced = new HashSet<string>();
            var nextOfferId = 1;

            // Seeded from the clock so two peers started together do not pick the same needs in lockstep.
            var random = new Random(Environment.TickCount);
            var nextFulfilAt = DateTime.UtcNow.AddSeconds(options.FulfilEverySeconds);

            while (!isCancelled())
            {
                session.Poll();

                pairWithDiscovered(session, discovery, options, announced);

                if (options.FulfilEverySeconds > 0 && DateTime.UtcNow >= nextFulfilAt)
                {
                    nextFulfilAt = DateTime.UtcNow.AddSeconds(options.FulfilEverySeconds);

                    fulfilARandomNeed(session, options, random, ref nextOfferId);
                }

                if (session.StatusMessage != lastStatus)
                {
                    lastStatus = session.StatusMessage;

                    Console.WriteLine($"[session] {lastStatus}");
                }

                if (session.State == SessionState.Faulted)
                {
                    Console.WriteLine("[session] faulted, giving up.");

                    return;
                }

                if (turn == 0 && session.State == SessionState.Connected)
                {
                    Console.WriteLine("[peer] paired. Send goods from the game's trading dock and they will show up here.");
                    ++turn;
                }

                InboundTrade trade;

                while ((trade = session.TryTakeTrade()) != null)
                {
                    ++totalReceived;

                    Console.WriteLine($"[recv] {trade.Quantity} x '{trade.ProductId}' from {trade.SenderName}");

                    // A test partner accepts everything: there is no world here to run out of room in.
                    session.SendTradeResult(trade.From, new TradeResultMessage
                    {
                        OfferId = trade.OfferId,
                        QuantityAccepted = trade.Quantity,
                        Message = "accepted by the test peer"
                    });

                    if (options.Echo)
                    {
                        // Send the same goods straight back, so one game can see a full round trip.
                        // Echoed straight back to whoever sent it, never broadcast.
                        session.SendTradeOfferTo(trade.From?.PeerGuid, new TradeOfferMessage
                        {
                            OfferId = nextOfferId++,
                            ProductId = trade.ProductId,
                            Quantity = trade.Quantity,
                            SenderName = options.Name
                        });

                        ++totalSent;

                        Console.WriteLine($"[echo] sent {trade.Quantity} x '{trade.ProductId}' back");
                    }
                }

                InboundTradeResult result;

                while ((result = session.TryTakeTradeResult()) != null)
                {
                    Console.WriteLine($"[result] partner accepted {result.QuantityAccepted} ({result.Message})");
                }

                Thread.Sleep(TURN_INTERVAL_MS);
            }

            Console.WriteLine($"[summary] sent {totalSent}, received {totalReceived} command payload(s).");
        }

        /// <summary>
        /// Ships goods for one need picked at random from the partners' lists.
        /// </summary>
        /// <remarks>
        /// Sent to the captain who asked for it, never broadcast: a shipment aimed at everyone would credit each
        /// connected player for goods only one of them requested.
        /// </remarks>
        private static void fulfilARandomNeed(PartySession session, TestPeerOptions options, Random random, ref int nextOfferId)
        {
            var candidates = new List<(string PeerGuid, string CaptainName, string ProductId)>();

            foreach (var partner in session.GetPartnerRequests())
            {
                foreach (var line in partner.Lines)
                {
                    candidates.Add((partner.PeerGuid, partner.CaptainName, line.ProductId));
                }
            }

            if (candidates.Count == 0)
            {
                Console.WriteLine("[fulfil] nobody is asking for anything yet");

                return;
            }

            var pick = candidates[random.Next(candidates.Count)];

            // A believable helping-hand amount rather than a round number every time.
            var quantity = random.Next(10, 101);

            var sent = session.SendTradeOfferTo(pick.PeerGuid, new TradeOfferMessage
            {
                OfferId = nextOfferId++,
                Kind = TradeKind.Product,
                ProductId = pick.ProductId,
                Quantity = quantity,
                SenderName = options.Name
            });

            Console.WriteLine(sent
                ? $"[fulfil] sent {quantity} x '{pick.ProductId}' to {pick.CaptainName}"
                : $"[fulfil] {pick.CaptainName} is no longer connected");
        }

        /// <summary>
        /// Same tie-break as the mod: both sides see each other at once, so only the lower identity dials and the
        /// pair ends up with a single link.
        /// </summary>
        private static void pairWithDiscovered(PartySession session, LanDiscovery discovery, TestPeerOptions options, HashSet<string> announced)
        {
            foreach (var party in discovery.GetDiscovered())
            {
                if (announced.Add(party.PeerGuid))
                {
                    var fit = party.IsCompatible(options.GameVersion, options.ModSetFingerprint) ? "compatible" : "INCOMPATIBLE";

                    Console.WriteLine($"[discovery] saw '{party.PeerName}' at {party.Address}:{party.Port} ({fit}) game='{party.GameVersion}' mods='{party.ModSetFingerprint}'");
                }

                if (!party.IsCompatible(options.GameVersion, options.ModSetFingerprint) || session.HasPeer(party.PeerGuid))
                {
                    continue;
                }

                if (string.CompareOrdinal(session.LocalPeerGuid, party.PeerGuid) >= 0)
                {
                    continue;
                }

                session.ConnectTo(party.Address, party.Port, party.PeerGuid);
            }
        }

        private static int totalBytes(List<byte[]> payloads)
        {
            var total = 0;

            foreach (var payload in payloads)
            {
                total += payload.Length;
            }

            return total;
        }

        /// <summary>
        /// Payloads are opaque to this program by design, so show a size and a hex preview rather than pretending
        /// to understand the contents.
        /// </summary>
        private static string describePayload(byte[] payload)
        {
            var previewLength = Math.Min(24, payload.Length);
            var hex = BitConverter.ToString(payload, 0, previewLength).Replace("-", " ");

            return $"{payload.Length,5} B  {hex}{(payload.Length > previewLength ? " ..." : string.Empty)}";
        }

        private static byte[] makeSyntheticPayload(int turn, string name)
        {
            var writer = new WireWriter();

            writer.WriteString($"synthetic from {name}");
            writer.WriteInt32(turn);

            return writer.ToArray();
        }

        private static void printUsage()
        {
            Console.WriteLine("CaptainParty test peer");
            Console.WriteLine();
            Console.WriteLine("  --host [port]              Listen for a peer.");
            Console.WriteLine("  --join <address> [port]    Connect to a host.");
            Console.WriteLine("  --name <name>              Peer name shown to the other side.");
            Console.WriteLine("  --game-version <v>         Reported game version; must match the host's.");
            Console.WriteLine("  --mod-set <fingerprint>    Reported mod set; must match the host's.");
            Console.WriteLine("  --wants <a,b>              Advertise these product ids as needs.");
            Console.WriteLine("  --fulfil <sec>             Ship goods for a random partner need every <sec> seconds.");
            Console.WriteLine("  --echo                     Send received goods straight back (single-game test).");
            Console.WriteLine("  --chatter <n>              Send a synthetic command every n turns (0 = never).");
            Console.WriteLine();
            Console.WriteLine($"Default port is {ProtocolConstants.DEFAULT_PORT}.");
        }
    }

    public sealed class TestPeerOptions
    {
        public bool IsHost;
        public string Host = "127.0.0.1";
        public int Port = ProtocolConstants.DEFAULT_PORT;
        public string Name = "TestPeer";
        public string GameVersion = string.Empty;
        public string ModSetFingerprint = string.Empty;
        public int ChatterEveryTurns;

        /// <summary>Product ids this peer advertises as needs, so the other side has something to fulfil.</summary>
        public List<string> Wants = new List<string>();
        public bool Echo;

        /// <summary>Seconds between unprompted shipments fulfilling a partner's need. 0 disables.</summary>
        public int FulfilEverySeconds;

        public static TestPeerOptions Parse(string[] args)
        {
            var options = new TestPeerOptions();
            var modeChosen = false;

            for (var i = 0; i < args.Length; ++i)
            {
                switch (args[i])
                {
                    case "--host":
                    {
                        options.IsHost = true;
                        modeChosen = true;

                        if (i + 1 < args.Length && int.TryParse(args[i + 1], out var port))
                        {
                            options.Port = port;
                            ++i;
                        }
                    }
                    break;

                    case "--join":
                    {
                        options.IsHost = false;
                        modeChosen = true;

                        if (i + 1 >= args.Length)
                        {
                            return null;
                        }

                        options.Host = args[++i];

                        if (i + 1 < args.Length && int.TryParse(args[i + 1], out var port))
                        {
                            options.Port = port;
                            ++i;
                        }
                    }
                    break;

                    case "--name":
                    {
                        if (i + 1 >= args.Length)
                        {
                            return null;
                        }

                        options.Name = args[++i];
                    }
                    break;

                    case "--game-version":
                    {
                        if (i + 1 >= args.Length)
                        {
                            return null;
                        }

                        options.GameVersion = args[++i];
                    }
                    break;

                    case "--mod-set":
                    {
                        if (i + 1 >= args.Length)
                        {
                            return null;
                        }

                        options.ModSetFingerprint = args[++i];
                    }
                    break;

                    case "--wants":
                    {
                        if (i + 1 >= args.Length)
                        {
                            return null;
                        }

                        foreach (var want in args[++i].Split(','))
                        {
                            if (!string.IsNullOrWhiteSpace(want))
                            {
                                options.Wants.Add(want.Trim());
                            }
                        }
                    }
                    break;

                    case "--fulfil":
                    case "--fulfill":
                    {
                        if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out var every))
                        {
                            return null;
                        }

                        options.FulfilEverySeconds = every;
                        ++i;
                    }
                    break;

                    case "--echo":
                    {
                        options.Echo = true;
                    }
                    break;

                    case "--chatter":
                    {
                        if (i + 1 >= args.Length || !int.TryParse(args[i + 1], out var every))
                        {
                            return null;
                        }

                        options.ChatterEveryTurns = every;
                        ++i;
                    }
                    break;

                    default:
                    {
                        return null;
                    }
                }
            }

            return modeChosen ? options : null;
        }
    }
}
