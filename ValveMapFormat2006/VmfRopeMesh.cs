using UnityEngine;

namespace AeternumGames.Chisel.Import.Source.ValveMapFormat2006
{
	/// <summary>
	/// The strip a rope is drawn as: two vertices per render point, widened into a camera-facing ribbon by the Cable
	/// shader.
	/// <para>
	/// Not a <see cref="LineRenderer"/>: its width is in world space, so distant ropes become thinner than a pixel and
	/// shimmer. Like Source (<c>ShouldUseFakeAA</c> in <c>c_rope.cpp</c>), the shader keeps a minimum screen-space
	/// width and fades the alpha instead, which needs the centre line in the vertex shader. This also works for
	/// several cameras in the same frame.
	/// </para>
	/// </summary>
	public static class VmfRopeMesh
	{
		/// <summary>
		/// Builds the strip, in the rope object's own space.
		/// <list type="bullet">
		/// <item><c>POSITION</c> - the point on the centre line, the same for both vertices of a pair.</item>
		/// <item><c>TANGENT</c> - xyz along the rope, w the side (-1 or +1).</item>
		/// <item><c>TEXCOORD0</c> - x along the rope (Source's V, see <see cref="VmfRope.TextureStep"/>), y across it.
		/// The Cable shader swaps them when sampling.</item>
		/// <item><c>TEXCOORD1</c> - x the rope's half width in metres, so ropes of different widths can share a
		/// material.</item>
		/// </list>
		/// </summary>
		/// <param name="points">The rope's render points, in the rope object's space</param>
		/// <param name="halfWidth">Half the rope's width, in metres</param>
		/// <param name="textureStep">How far the texture advances per point (negative: textures import upside down)</param>
		public static Mesh Build(Vector3[] points, float halfWidth, float textureStep)
		{
			if (points == null || points.Length < 2)
				return null;

			var count     = points.Length;
			var vertices  = new Vector3[count * 2];
			var tangents  = new Vector4[count * 2];
			var uv        = new Vector2[count * 2];
			var uv2       = new Vector2[count * 2];
			var triangles = new int[(count - 1) * 6];

			for (int i = 0; i < count; i++)
			{
				// The direction from the previous to the next point, so the ribbon doesn't twist at kinks
				var previous = points[Mathf.Max(i - 1, 0)];
				var next     = points[Mathf.Min(i + 1, count - 1)];
				var along    = next - previous;
				// Coincident points have no direction; widen the window until there is one
				for (int step = 1; along.sqrMagnitude < 1e-12f && step < count; step++)
				{
					previous = points[Mathf.Max(i - step, 0)];
					next     = points[Mathf.Min(i + step, count - 1)];
					along    = next - previous;
				}
				along = along.sqrMagnitude < 1e-12f ? Vector3.forward : along.normalized;

				var v = i * 2;
				vertices[v]     = points[i];
				vertices[v + 1] = points[i];
				tangents[v]     = new Vector4(along.x, along.y, along.z, -1f);
				tangents[v + 1] = new Vector4(along.x, along.y, along.z,  1f);
				uv[v]           = new Vector2(textureStep * i, 0f);
				uv[v + 1]       = new Vector2(textureStep * i, 1f);
				uv2[v]          = new Vector2(halfWidth, 0f);
				uv2[v + 1]      = new Vector2(halfWidth, 0f);

				if (i + 1 < count)
				{
					var t = i * 6;
					triangles[t]     = v;
					triangles[t + 1] = v + 1;
					triangles[t + 2] = v + 2;
					triangles[t + 3] = v + 1;
					triangles[t + 4] = v + 3;
					triangles[t + 5] = v + 2;
				}
			}

			var mesh = new Mesh { name = "Rope" };
			mesh.indexFormat = count * 2 > 65000 ? UnityEngine.Rendering.IndexFormat.UInt32
												 : UnityEngine.Rendering.IndexFormat.UInt16;
			mesh.vertices  = vertices;
			mesh.tangents  = tangents;
			mesh.uv        = uv;
			mesh.uv2       = uv2;
			mesh.triangles = triangles;
			// No normals: the strip faces the camera, so the shader computes them
			mesh.RecalculateBounds();
			// The shader widens the strip in screen space, which can be metres at a distance, so the bounds are padded
			// to keep the rope from being culled while it's on screen
			var bounds = mesh.bounds;
			bounds.Expand(2f * Mathf.Max(halfWidth, 0.5f) + 2f);
			mesh.bounds = bounds;
			return mesh;
		}
	}
}
