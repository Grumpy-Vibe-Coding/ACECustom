using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;

using ACE.Entity.Enum;
using ACE.Server.Managers;
using ACE.Server.Network;
using ACE.Server.Network.GameMessages.Messages;

namespace ACE.Server.Command.Handlers
{
    /// <summary>
    /// /bagcatalog: the plugins' channel to the Salvage Bag catalogue (BagCatalog). Not for typing - a plugin sends it and reads the answer:
    ///   /bagcatalog wire version  ->  [[BCV]]schema|version
    ///   /bagcatalog wire catalog  ->  [[BC+]]version|i/n|part  (n lines; the parts joined are the JSON)
    ///   a refusal                 ->  [[BCE]]reason
    /// The lines go out as chat type 32: the retail client prints types 0 to 31 only, and hands plugins every line (the storage plugin's
    /// channel works the same way). A plugin keeps the catalogue and its version, asks for the version at login and fetches the catalogue
    /// only when it changed.
    /// </summary>
    public static class BagCatalogCommands
    {
        private const ChatMessageType WireChat = (ChatMessageType)32;

        /// <summary>The least time between two asks of the same kind on one login. The catalogue is the same for everyone and changes at
        /// most once per BagCatalog.CacheFor, so the whole of it is given no more often than that.</summary>
        internal static readonly TimeSpan VersionEvery = TimeSpan.FromSeconds(2);
        internal static readonly TimeSpan CatalogEvery = BagCatalog.CacheFor;

        /// <summary>(character, verb) -> the login that asked last (the player's LoginTimestamp: a value, so no session or player is kept
        /// alive here) and when, in Environment.TickCount64 milliseconds (elapsed time: a change of the host clock can't stretch it).
        /// Keyed on the login too, so a relog - through character select as well - asks again at once.</summary>
        private static readonly ConcurrentDictionary<(uint Character, string Verb), (double Login, long AtMs)> lastAsk = new();

        [CommandHandler("bagcatalog", AccessLevel.Player, CommandHandlerFlag.RequiresWorld, 0,
            "The Salvage Bag catalogue for plugins: every bag, what it does and its odds at each tier.",
            "wire version | wire catalog  (sent by plugins, not typed)")]
        public static void HandleBagCatalog(Session session, params string[] parameters)
        {
            var player = session?.Player;
            if (player == null)
                return;

            var verb = parameters.Length >= 2 && parameters[0].Equals("wire", StringComparison.OrdinalIgnoreCase)
                ? parameters[1].ToLowerInvariant() : "";
            if (verb != "version" && verb != "catalog")
            {
                ChatPacket.SendServerMessage(session, "Plugins such as the Bag Simulator read the Salvage Bag catalogue through this command. There is nothing to type here.", ChatMessageType.Broadcast);
                return;
            }

            if (!MayAsk(player.Guid.Full, player.LoginTimestamp ?? 0, verb, Environment.TickCount64))
            {
                Send(session, "[[BCE]]too soon - ask again in a moment");
                return;
            }

            // the build reads 15 tier profiles: off the world thread (BagCatalog runs one build at a time for everyone)
            Task.Run(async () =>
            {
                var built = await BagCatalog.GetAsync().ConfigureAwait(false);
                if (session.Player != player)
                    return;   // logged out meanwhile
                if (built == null)
                {
                    Send(session, "[[BCE]]the catalogue is not available right now");
                    return;
                }
                if (verb == "version")
                {
                    Send(session, $"[[BCV]]{BagCatalog.Schema}|{built.Version}");
                    return;
                }
                foreach (var line in BagCatalog.Lines(built.Json, built.Version))
                    Send(session, line);
            });
        }

        private static void Send(Session session, string line) => ChatPacket.SendServerMessage(session, line, WireChat);

        /// <summary>Whether this character may ask this now; records the ask when it may. A character's entries are a few bytes, and the
        /// map is emptied of old ones when it grows past a few thousand.</summary>
        internal static bool MayAsk(uint character, double login, string verb, long nowMs)
        {
            var every = (long)(verb == "catalog" ? CatalogEvery : VersionEvery).TotalMilliseconds;
            var key = (character, verb);
            if (lastAsk.TryGetValue(key, out var last) && last.Login == login && nowMs - last.AtMs < every)
                return false;
            lastAsk[key] = (login, nowMs);
            if (lastAsk.Count > 4000)
                foreach (var kv in lastAsk)
                    if (nowMs - kv.Value.AtMs > (long)CatalogEvery.TotalMilliseconds)
                        lastAsk.TryRemove(kv.Key, out _);
            return true;
        }
    }
}
