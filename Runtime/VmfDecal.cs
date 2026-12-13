using System;
using UnityEngine;

namespace AeternumGames.Chisel.Import.Source.ValveMapFormat2006
{
	/// <summary>
	/// A Source decal entity (<c>infodecal</c>, <c>info_overlay</c> or <c>info_projecteddecal</c>), with its
	/// placement values kept as the map wrote them, in Source units and axes. <c>VmfChiselDecals</c> draws it
	/// with Chisel decals.
	/// <list type="bullet">
	/// <item><c>infodecal</c>: a point and a material, placed on the first solid entity (or the world) near the
	/// point (<c>CDecal::StaticDecal</c>).</item>
	/// <item><c>info_overlay</c>: a quad in its own basis, clipped onto the brush faces in its <c>sides</c> key
	/// (<c>Overlay_GetFromEntity</c> in vbsp).</item>
	/// <item><c>info_projecteddecal</c>: projected along its angles, up to <c>Distance</c>
	/// (<c>CProjectedDecal::ProjectDecal</c>).</item>
	/// </list>
	/// <para>
	/// In the runtime assembly because Unity can't add components from an editor assembly. Its GameObject is
	/// tagged EditorOnly, so the data stays out of player builds.
	/// </para>
	/// </summary>
	[DisallowMultipleComponent]
	public sealed class VmfDecal : MonoBehaviour
	{
		public enum DecalType
		{
			InfoDecal,
			InfoOverlay,
			InfoProjectedDecal
		}

		/// <summary>A brush face an info_overlay lists, looked up in the map it came from.</summary>
		[Serializable]
		public struct Side
		{
			/// <summary>The Hammer side id, as the overlay lists it.</summary>
			public int sideId;

			/// <summary>The Hammer id of the solid the side belongs to, or -1 when no solid in the map has that side.</summary>
			public int solidId;

			/// <summary>The side's position among its solid's sides, or -1 when unresolved.</summary>
			public int sideIndex;

			/// <summary>The Hammer id of the brush entity that owns the solid, or -1 for world geometry.</summary>
			public int entityId;
		}

		public DecalType type;

		/// <summary>The Hammer id of the entity.</summary>
		public int entityId;

		/// <summary><c>targetname</c>. A named infodecal is applied when it is fired rather than when the map spawns.</summary>
		public string targetName = "";

		/// <summary>The material: <c>texture</c> for infodecal and info_projecteddecal, <c>material</c> for
		/// info_overlay.</summary>
		public string material = "";

		/// <summary><c>origin</c>, in Source units. Not used for an info_overlay, which is placed by
		/// <see cref="basisOrigin"/>.</summary>
		public Vector3 origin;

		/// <summary><c>spawnflags</c>.</summary>
		public int spawnFlags;

		/// <summary>infodecal <c>LowPriority</c>.</summary>
		[Header("infodecal")]
		public bool lowPriority;

		/// <summary>info_projecteddecal <c>angles</c>: Source pitch, yaw and roll, in degrees.</summary>
		[Header("info_projecteddecal")]
		public Vector3 angles;

		/// <summary>info_projecteddecal <c>Distance</c>, in Source units: how far the client projects it.</summary>
		public float distance;

		/// <summary>info_overlay <c>BasisOrigin</c>, in Source units.</summary>
		[Header("info_overlay")]
		public Vector3 basisOrigin;

		/// <summary>info_overlay <c>BasisU</c>.</summary>
		public Vector3 basisU;

		/// <summary>info_overlay <c>BasisV</c>.</summary>
		public Vector3 basisV;

		/// <summary>info_overlay <c>BasisNormal</c>.</summary>
		public Vector3 basisNormal;

		/// <summary>info_overlay <c>uv0</c> to <c>uv3</c>: the quad's corners, as distances along <see cref="basisU"/>
		/// and <see cref="basisV"/> from <see cref="basisOrigin"/>, in Source units.</summary>
		public Vector3[] corners = new Vector3[4];

		/// <summary>info_overlay <c>StartU</c> and <c>EndU</c>.</summary>
		public Vector2 textureU;

		/// <summary>info_overlay <c>StartV</c> and <c>EndV</c>.</summary>
		public Vector2 textureV;

		/// <summary>info_overlay <c>RenderOrder</c>, 0 to 3.</summary>
		public int renderOrder;

		/// <summary>info_overlay <c>fademindist</c>, in Source units.</summary>
		public float fadeMinDistance;

		/// <summary>info_overlay <c>fademaxdist</c>, in Source units.</summary>
		public float fadeMaxDistance;

		/// <summary>info_overlay <c>sides</c>: the only faces it covers.</summary>
		public Side[] sides = Array.Empty<Side>();
	}
}
