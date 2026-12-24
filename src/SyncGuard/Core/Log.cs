using System;
using Owlcat.Runtime.Core.Logging;
using UnityModManagerNet;

namespace SyncGuard.Core
{
    /// <summary>
    /// Writes to the game's own log (GameLogFull.txt, channel "SyncGuard") so that one file
    /// tells the whole story, and falls back to the mod manager's log if that fails.
    /// Logging must never throw into game code.
    /// </summary>
    internal static class Log
    {
        private static LogChannel? _channel;
        private static UnityModManager.ModEntry.ModLogger? _fallback;

        public static bool Verbose { get; set; }

        public static void Init(UnityModManager.ModEntry.ModLogger fallback)
        {
            _fallback = fallback;
            try
            {
                _channel = LogChannelFactory.GetOrCreate("SyncGuard");
            }
            catch (Exception e)
            {
                fallback.Error("Game log channel unavailable, using the mod manager log: " + e.Message);
            }
        }

        public static void Info(string message)
        {
            try
            {
                if (_channel != null)
                {
                    _channel.Log(message);
                }
                else
                {
                    _fallback?.Log(message);
                }
            }
            catch
            {
                // Nothing sensible left to do if logging itself fails.
            }
        }

        public static void Debug(string message)
        {
            if (Verbose)
            {
                Info(message);
            }
        }

        public static void Warn(string message)
        {
            try
            {
                if (_channel != null)
                {
                    _channel.Warning(message);
                }
                else
                {
                    _fallback?.Warning(message);
                }
            }
            catch
            {
            }
        }

        public static void Error(string message)
        {
            try
            {
                if (_channel != null)
                {
                    _channel.Error(message);
                }
                else
                {
                    _fallback?.Error(message);
                }
            }
            catch
            {
            }
        }

        public static void Error(string message, Exception exception)
        {
            Error(message + ": " + exception);
        }
    }
}
