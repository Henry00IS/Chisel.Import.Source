using System.Collections.Generic;
using UnityEngine;

namespace AeternumGames.Chisel.Import.Source.ValveMapFormat2006
{
    /// <summary>
    /// Ropes, cables and wires, built as in Source (CRopeKeyframe in rope.cpp, C_RopeKeyframe in c_rope.cpp). Source
    /// units, z up.
    /// <para>
    /// Each move_rope or keyframe_rope draws at most one rope, to the entity its NextKey names. The rope is simulated
    /// as a few nodes, then drawn as a camera-facing strip along a Catmull-Rom spline through them.
    /// </para>
    /// </summary>
    public static class VmfRope
    {
        /// <summary>A rope entity's settings, as networked.</summary>
        public struct Settings
        {
            /// <summary>Simulated nodes, 2 to 10 (Type)</summary>
            public int Nodes;
            /// <summary>Spline points drawn between two nodes, 0 to 7 (Subdiv)</summary>
            public int Subdivisions;
            /// <summary>Drawn zig-zagging with three fixed spline points between nodes (Barbed)</summary>
            public bool Barbed;
            /// <summary>The far end hangs free (Dangling)</summary>
            public bool Dangling;
            /// <summary>Length added to the distance between the end points, less 100 (Slack)</summary>
            public int Slack;
            /// <summary>Width of the strip, in units (Width)</summary>
            public float Width;
            /// <summary>Units of rope per texel along it, divided by 4 (TextureScale)</summary>
            public float TextureScale;
            /// <summary>The rope's material (RopeMaterial)</summary>
            public string Material;
        }

        /// <summary>One rope and the entity it ends at; End is null for a dangling rope without one.</summary>
        public struct Link
        {
            public VmfEntity Rope;
            public VmfEntity End;
        }

        public const string kDefaultMaterial = "cable/cable";

        const int kMaxNodes      = 10;   // ROPE_MAX_SEGMENTS
        const int kType1Nodes    = 4;    // ROPE_TYPE1_NUMSEGMENTS
        const int kType2Nodes    = 2;    // ROPE_TYPE2_NUMSEGMENTS
        const int kDefaultNodes  = 5;    // CRopeKeyframe's constructor
        const int kMaxSubdivisions = 7;  // MAX_ROPE_SUBDIVS - 1
        const int kSlackFudge    = -100; // ROPESLACK_FUDGEFACTOR

        /// <summary>
        /// Simulation steps, enough for long, slack ropes to settle.
        /// </summary>
        public const int kSettleSteps = 2000;

        /// <summary>A rope entity's settings, with CRopeKeyframe's defaults, truncated to their network bit widths.</summary>
        public static Settings SettingsOf(VmfEntity rope)
        {
            // An empty key reads as 0
            var keys = rope.PropertyText;
            var settings = new Settings
            {
                Nodes        = kDefaultNodes,
                Slack        = SignExtend(keys.ContainsKey("Slack") ? rope.GetInteger("Slack") : 0, 12),
                Width        = keys.ContainsKey("Width") ? rope.GetFloat("Width") : 2,
                // Sent as a float within [0.1, 10]
                TextureScale = Mathf.Clamp(keys.ContainsKey("TextureScale") ? rope.GetFloat("TextureScale") : 4, 0.1f, 10.0f),
                Dangling     = rope.GetInteger("Dangling") == 1,
                Barbed       = rope.GetInteger("Barbed") == 1,
                Material     = kDefaultMaterial,
            };

            if (keys.ContainsKey("Type"))
            {
                var type = rope.GetInteger("Type");
                settings.Nodes = (type == 0) ? kMaxNodes : (type == 1) ? kType1Nodes : kType2Nodes;
            }

            // Sent in 4 bits, drawn at most 7
            var subdivisions = keys.ContainsKey("Subdiv") ? rope.GetInteger("Subdiv") : 2;
            settings.Subdivisions = Mathf.Min(subdivisions & 15, kMaxSubdivisions);

            // In Source the key read last wins; key order isn't kept, so RopeMaterial takes precedence over the
            // legacy RopeShader
            var material = rope.GetText("RopeMaterial");
            if (material != null)
                settings.Material = material;
            else if (keys.ContainsKey("RopeShader"))
            {
                var shader = rope.GetInteger("RopeShader");
                settings.Material = (shader == 0) ? "cable/cable" : (shader == 1) ? "cable/rope" : "cable/chain";
            }
            return settings;
        }

        /// <summary>Whether an entity is a rope (move_rope or keyframe_rope)</summary>
        public static bool IsRope(VmfEntity entity)
        {
            return entity.ClassName == "move_rope" || entity.ClassName == "keyframe_rope";
        }

        /// <summary>
        /// The ropes these entities draw, in map order: one per rope entity whose NextKey finds an entity, or that
        /// dangles (CRopeKeyframe::Activate). NextKey resolves to the first matching entity (<see cref="NamesMatch"/>)
        /// that isn't hidden; for a hidden rope, hidden entities count too.
        /// </summary>
        public static List<Link> Links(IReadOnlyList<VmfEntity> entities)
        {
            var links = new List<Link>();
            NameIndex compiled = null, all = null;
            foreach (var entity in entities)
            {
                if (!IsRope(entity))
                    continue;
                VmfEntity end = null;
                var nextKey = entity.GetText("NextKey");
                if (!string.IsNullOrEmpty(nextKey))
                {
                    var names = entity.IsHidden ? (all ??= new NameIndex(entities, includeHidden: true))
                                                : (compiled ??= new NameIndex(entities, includeHidden: false));
                    end = names.Find(nextKey);
                }
                if (end == null && !SettingsOf(entity).Dangling)
                    continue;
                links.Add(new Link { Rope = entity, End = end });
            }
            return links;
        }

        /// <summary>
        /// NamesMatch (baseentity.cpp): case-insensitive for ASCII, with a '*' in the query matching any remainder.
        /// </summary>
        public static bool NamesMatch(string query, string name)
        {
            var i = 0;
            for (; i < query.Length && i < name.Length; i++)
            {
                if (!SameAsciiLetter(query[i], name[i]))
                    break;
            }
            if (i == query.Length && i == name.Length)
                return true;
            return i < query.Length && query[i] == '*';
        }

        static bool SameAsciiLetter(char a, char b)
        {
            if (a == b)
                return true;
            return IsAsciiLetter(a) && IsAsciiLetter(b) && (a | 0x20) == (b | 0x20);
        }

        static bool IsAsciiLetter(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
        }

        /// <summary>The first entity matching a name (CGlobalEntityList::FindEntityByName)</summary>
        sealed class NameIndex
        {
            readonly IReadOnlyList<VmfEntity> entities;
            readonly bool includeHidden;
            // Lookup for queries without a '*'
            readonly Dictionary<string, VmfEntity> firstByName = new(AsciiIgnoreCase.Instance);

            public NameIndex(IReadOnlyList<VmfEntity> entities, bool includeHidden)
            {
                this.entities = entities;
                this.includeHidden = includeHidden;
                foreach (var entity in entities)
                {
                    if (TryGetName(entity, out var name) && !firstByName.ContainsKey(name))
                        firstByName.Add(name, entity);
                }
            }

            bool TryGetName(VmfEntity entity, out string name)
            {
                name = null;
                if (entity.IsHidden && !includeHidden)
                    return false;
                name = entity.GetText("targetname");
                return !string.IsNullOrEmpty(name);
            }

            public VmfEntity Find(string query)
            {
                // "!player" and similar only exist at runtime
                if (string.IsNullOrEmpty(query) || query[0] == '!')
                    return null;
                if (query.IndexOf('*') < 0)
                    return firstByName.TryGetValue(query, out var found) && found != null ? found : null;
                foreach (var entity in entities)
                {
                    if (TryGetName(entity, out var name) && NamesMatch(query, name))
                        return entity;
                }
                return null;
            }
        }

        sealed class AsciiIgnoreCase : IEqualityComparer<string>
        {
            public static readonly AsciiIgnoreCase Instance = new();

            public bool Equals(string x, string y)
            {
                if (x == null || y == null)
                    return x == y;
                if (x.Length != y.Length)
                    return false;
                for (var i = 0; i < x.Length; i++)
                {
                    if (!SameAsciiLetter(x[i], y[i]))
                        return false;
                }
                return true;
            }

            public int GetHashCode(string text)
            {
                var hash = 17;
                foreach (var c in text)
                    hash = hash * 31 + (IsAsciiLetter(c) ? (c | 0x20) : c);
                return hash;
            }
        }

        /// <summary>
        /// An entity's origin in Source units, or the world origin when it has none.
        /// </summary>
        public static Vector3 OriginOf(VmfEntity entity)
        {
            return entity.TryGetProperty("origin", out VmfVector3 origin) ? new Vector3(origin.X, origin.Y, origin.Z) : Vector3.zero;
        }

        /// <summary>
        /// The truncated distance between the end points, 0 without an end (CRopeKeyframe::RecalculateLength). Sent
        /// in 15 bits.
        /// </summary>
        public static int RopeLength(Vector3 start, Vector3 end, bool hasEnd)
        {
            return hasEnd ? SignExtend((int)(start - end).magnitude, 15) : 0;
        }

        /// <summary>
        /// The maximum length of a link between two nodes: rope length plus slack less 100, divided over the links in
        /// whole units, at least 0 (C_RopeKeyframe::RecomputeSprings).
        /// </summary>
        public static float SpringLength(int ropeLength, int slack, int nodes)
        {
            return Mathf.Max((ropeLength + slack + kSlackFudge) / (nodes - 1), 0);
        }

        /// <summary>
        /// The settled rope nodes, simulated as in CSimplePhysics::Simulate and CBaseRopePhysics::ApplyConstraints.
        /// Simulated rather than solved as a catenary, because the solver's slack makes taut ropes sag a little too.
        /// </summary>
        /// <param name="end">Where the far end starts; a dangling rope without an end starts toward the world origin.</param>
        /// <param name="lockEnd">False for a dangling rope, whose far end then falls.</param>
        public static Vector3[] Settle(Vector3 start, Vector3 end, float springLength, int nodes, bool lockEnd, int steps = kSettleSteps)
        {
            const float kTimeStep = 1.0f / 50;
            const float kDamping  = 0.98f;
            var gravityStep = new Vector3(0, 0, -1500) * (kTimeStep * kTimeStep * 0.5f);

            // Relative to the start for float precision
            var endPoint = end - start;
            var position = new Vector3[nodes];
            var previous = new Vector3[nodes];
            for (var i = 0; i < nodes; i++)
            {
                position[i] = endPoint * ((float)i / (nodes - 1));
                previous[i] = position[i];
            }

            var springLengthSquared = springLength * springLength;
            for (var step = 0; step < steps; step++)
            {
                for (var i = 0; i < nodes; i++)
                {
                    var current = position[i];
                    position[i] = current + (current - previous[i]) * kDamping + gravityStep;
                    previous[i] = current;
                }

                for (var iteration = 0; iteration < 3; iteration++)
                {
                    for (var i = 0; i < nodes - 1; i++)
                    {
                        var link = position[i] - position[i + 1];
                        var lengthSquared = link.sqrMagnitude;
                        if (lengthSquared <= springLengthSquared)
                            continue;
                        link *= 1 - springLength / Mathf.Sqrt(lengthSquared);
                        position[i]     -= link * 0.5f;
                        position[i + 1] += link * 0.5f;
                    }
                    position[0] = Vector3.zero;
                    if (lockEnd)
                        position[nodes - 1] = endPoint;
                }
            }

            for (var i = 0; i < nodes; i++)
                position[i] += start;
            return position;
        }

        // Spline positions between two nodes for barbed ropes
        static readonly float[] kBarbedSubdivisions = { 1.5f, -0.5f, 0.5f };

        /// <summary>Spline points drawn between two nodes</summary>
        public static int DrawnSubdivisions(Settings settings)
        {
            return settings.Barbed ? kBarbedSubdivisions.Length : settings.Subdivisions;
        }

        /// <summary>
        /// The points the strip is drawn through (C_RopeKeyframe::BuildRope): every node, with Catmull-Rom spline
        /// points between them, clamping to the first and last node.
        /// </summary>
        public static Vector3[] RenderPoints(Vector3[] nodes, int subdivisions, bool barbed)
        {
            var count = barbed ? kBarbedSubdivisions.Length : subdivisions;
            var last = nodes.Length - 1;
            var points = new Vector3[nodes.Length + last * count];
            var written = 0;
            var previousNode = 0;
            for (var node = 0; node < nodes.Length; node++)
            {
                points[written++] = nodes[node];
                if (node == last)
                    break;

                var next = node + 1;
                var nextNext = Mathf.Min(node + 2, last);
                var p1 = nodes[previousNode];
                var p2 = nodes[node];
                var p3 = nodes[next];
                var p4 = nodes[nextNext];
                // Catmull_Rom_Spline_Matrix
                var cubic     = 0.5f * ((-1 * p1) + (3 * p2) + (-3 * p3) + p4);
                var quadratic = 0.5f * ((2 * p1) + (-5 * p2) + (4 * p3) - p4);
                var linear    = 0.5f * ((-1 * p1) + p3);
                for (var i = 0; i < count; i++)
                {
                    var t = barbed ? kBarbedSubdivisions[i] : (float)(i + 1) / (count + 1);
                    points[written++] = p2 + (t * linear) + ((t * t) * quadratic) + ((t * t * t) * cubic);
                }
                previousNode = node;
            }
            return points;
        }

        /// <summary>
        /// The texture advance per drawn point, in texture heights (BuildRope).
        /// </summary>
        /// <param name="textureHeight">The height of the material's base texture in texels (GetMappingHeight)</param>
        public static float TextureStep(int ropeLength, Settings settings, int textureHeight)
        {
            var texelsPerUnit = 4.0f / settings.TextureScale;
            var totalTexels = texelsPerUnit * ((float)ropeLength + settings.Slack + kSlackFudge);
            var points = (settings.Nodes - 1) * DrawnSubdivisions(settings) + 1;
            return (totalTexels / points) / textureHeight;
        }

        static int SignExtend(int value, int bits)
        {
            var shift = 32 - bits;
            return (value << shift) >> shift;
        }
    }
}
