using System;
using System.Collections.Generic;
using System.Reflection;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities.Base;
using Kingmaker.Networking.Hash;
using Kingmaker.Networking.Serialization;
using Kingmaker.Utility.Random;
using Newtonsoft.Json;
using StateHasher.Core;
using SyncGuard.Core;
using SyncGuard.Fixes;
using SyncGuard.Logic;

namespace SyncGuard.Diagnostics
{
    /// <summary>A digest table plus, for every key, a human-readable name of the thing it stands for.</summary>
    internal sealed class LocalDigest
    {
        public LocalDigest(int tick)
        {
            Table = new DigestTable(tick);
        }

        public DigestTable Table { get; }

        public Dictionary<ulong, string> Labels { get; } = new Dictionary<ulong, string>();

        public void Add(string key, string label, ulong value)
        {
            ulong hashedKey = Fnv.Hash64(key);
            Table.Set(hashedKey, value);
            Labels[hashedKey] = label;
        }

        public string Label(ulong key)
        {
            return Labels.TryGetValue(key, out string? label) ? label : "?";
        }
    }

    /// <summary>
    /// Breaks the game state down into separately hashed pieces: the five slices the game
    /// itself hashes, every hashable member of the player state, every random-number stream
    /// and every entity. The game's per-tick hash only says "something differs"; comparing
    /// two of these tables says what.
    ///
    /// Each piece is hashed with the game's own generated hashers, on its own (the game's
    /// reference tracker is reset before each one), so the value of a piece does not depend
    /// on the order in which pieces are visited. This only reads state, through the same
    /// generated GetHash128 code the game itself runs every tick. It must be called from a
    /// desync handler, where no other hashing is in progress.
    /// </summary>
    internal static class StateDigest
    {
        private static FieldInfo[]? _playerFields;

        public static LocalDigest Build(int tick, ref HashableState state)
        {
            var digest = new LocalDigest(tick);

            AddPiece(digest, "slice.player", "slice: player", state.player);
            AddPiece(digest, "slice.sceneEntities", "slice: party and cross-scene entities", state.sceneEntitiesState);
            AddPiece(digest, "slice.area", "slice: area", state.areaPersistentState);
            AddPiece(digest, "slice.random", "slice: random streams", state.randomState);
            AddPiece(digest, "slice.syncData", "slice: synchronized player data", state.synchronizedData);
            AddPiece(digest, "slice.signals", "slice: signals", state.signalService);

            AddPlayerMembers(digest, state.player);
            AddRandomStreams(digest);

            AddEntities(digest, state.sceneEntitiesState);
            try
            {
                if (state.areaPersistentState != null)
                {
                    // AreaPersistentState.GetHash128 hashes Area and MainState (not unloaded m_AddStates).
                    if (state.areaPersistentState.Area != null)
                    {
                        AddPiece(digest, "area.entity", "area entity: " + Describe(state.areaPersistentState.Area), state.areaPersistentState.Area);
                    }

                    AddEntities(digest, state.areaPersistentState.MainState);
                }
            }
            catch (Exception e)
            {
                Log.Debug("Area scene states unavailable: " + e.Message);
            }

            return digest;
        }

        private static void AddPiece(LocalDigest digest, string key, string label, object? piece)
        {
            if (piece is IHashable hashable && TryHash(hashable, out ulong value))
            {
                digest.Add(key, label, value);
            }
        }

        // Every member of Kingmaker.Player that is itself a hashable object: quest book, etudes,
        // unlockable flags, vendors, cargo, the ship and so on. Found by reflection so that members
        // added by a game update are picked up without changing this mod.
        private static void AddPlayerMembers(LocalDigest digest, Kingmaker.Player? player)
        {
            if (player == null)
            {
                return;
            }

            try
            {
                _playerFields ??= typeof(Kingmaker.Player).GetFields(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                foreach (FieldInfo field in _playerFields)
                {
                    if (field.FieldType.IsValueType || field.FieldType == typeof(string) || !IsSynchronized(field))
                    {
                        continue;
                    }

                    if (field.GetValue(player) is IHashable member && TryHash(member, out ulong value))
                    {
                        string name = MemberName(field.Name);
                        digest.Add("player." + name, "player." + name, value);
                    }
                }
            }
            catch (Exception e)
            {
                Log.Debug("Player members unavailable: " + e.Message);
            }
        }

        // The game's state hash covers a member only if it is saved ([JsonProperty]) and not marked
        // [GameStateIgnore]. Tutorials and inspected-unit knowledge, for example, are kept per machine;
        // listing them as "differs" would point at something the game never compares.
        private static bool IsSynchronized(FieldInfo field)
        {
            MemberInfo member = field;
            string name = MemberName(field.Name);
            if (!ReferenceEquals(name, field.Name))
            {
                // An auto-property carries its attributes itself, not on the compiler-made field.
                PropertyInfo? property = (field.DeclaringType ?? typeof(Kingmaker.Player)).GetProperty(
                    name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (property != null)
                {
                    member = property;
                }
            }

            return Attribute.IsDefined(member, typeof(JsonPropertyAttribute))
                && !Attribute.IsDefined(member, typeof(GameStateIgnoreAttribute));
        }

        // The same per-stream value the game feeds into its random-state slice.
        private static void AddRandomStreams(LocalDigest digest)
        {
            try
            {
                foreach (var stream in PFStatefulRandom.Serializable)
                {
                    // A stream that is left out of the state hash cannot be the cause of a desync.
                    if (stream != null && !VisualStreamsMaskFix.IsMasked(stream))
                    {
                        digest.Add("rng." + stream.Name, "random stream " + stream.Name, unchecked((ulong)(uint)stream.State.GetHashCode()));
                    }
                }
            }
            catch (Exception e)
            {
                Log.Debug("Random streams unavailable: " + e.Message);
            }
        }

        private static void AddEntities(LocalDigest digest, SceneEntitiesState? scene)
        {
            if (scene == null)
            {
                return;
            }

            try
            {
                List<Entity> entities = scene.AllEntityData;
                for (int i = 0; i < entities.Count; i++)
                {
                    Entity entity = entities[i];
                    if (entity == null || !TryHash(entity, out ulong value))
                    {
                        continue;
                    }

                    digest.Add("ent." + entity.UniqueId, Describe(entity), value);
                }
            }
            catch (Exception e)
            {
                Log.Debug("Entities of a scene unavailable: " + e.Message);
            }
        }

        private static bool TryHash(IHashable piece, out ulong value)
        {
            try
            {
                RecursiveReferences.Reset();
                RecursiveReferences.Add(piece);
                value = Fnv.Hash64(piece.GetHash128().ToString());
                return true;
            }
            catch (Exception)
            {
                value = 0;
                return false;
            }
            finally
            {
                RecursiveReferences.Reset();
            }
        }

        private static string Describe(Entity entity)
        {
            try
            {
                return entity.ToString();
            }
            catch (Exception)
            {
                return entity.GetType().Name + "#" + entity.UniqueId;
            }
        }

        // "<Name>k__BackingField" -> "Name", "m_Name" stays as it is.
        private static string MemberName(string fieldName)
        {
            if (fieldName.Length > 2 && fieldName[0] == '<')
            {
                int end = fieldName.IndexOf('>');
                if (end > 1)
                {
                    return fieldName.Substring(1, end - 1);
                }
            }

            return fieldName;
        }
    }
}
