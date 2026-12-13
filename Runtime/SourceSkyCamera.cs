using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace AeternumGames.Chisel.Import.Source.ValveMapFormat2006
{
	/// <summary>
	/// Source's 3D skybox (sky_camera): a miniature of the far scenery, drawn behind the level and visible through its
	/// sky faces (CSkyboxView, viewrender.cpp).
	/// <para>
	/// A hidden companion camera renders the miniature into a texture for each camera that shows the level
	/// (<see cref="SourceViewCompanions"/>). The skybox and Sky Face materials show that texture, or the 2D sky when
	/// there is none. The global data is set per camera: with several of these, the one enabled last is used.
	/// </para>
	/// </summary>
	[ExecuteAlways, DisallowMultipleComponent]
	public sealed class SourceSkyCamera : MonoBehaviour
	{
		/// <summary>sky_camera's scale: the level is this many times the size of the miniature</summary>
		public float scale = 16;

		/// <summary>The imported map's root, which is Source's world origin. Null means Unity's world origin.</summary>
		public Transform level;

		/// <summary>The sky view's near plane: 2 Source units, as in CSkyboxView::DrawInternal</summary>
		public float nearClipPlane = 0.038f;

		/// <summary>
		/// sky_camera's own fog, used for the 3D skybox instead of the level's. The distances are already divided by
		/// <see cref="scale"/>, as CSkyboxView::Enable3dSkyboxFog does at render time; maxDensity is not scaled.
		/// See <see cref="SourceFog"/>.
		/// </summary>
		[Header("sky_camera's own fog")]
		public bool  fogEnabled;
		public Color fogColor          = new Color(0.725f, 0.906f, 1.0f);
		public Color fogColorSecondary = new Color(0.592f, 0.855f, 1.0f);
		public bool  fogBlend;
		public Vector3 fogDirection = Vector3.forward;
		public float fogStart      = 3.66f;
		public float fogEnd        = 17.16f;
		public float fogMaxDensity = 1.0f;

		// For the fog pass to find the sky camera a companion belongs to
		static readonly List<SourceSkyCamera> s_All = new List<SourceSkyCamera>();

		/// <summary>
		/// The 3D skybox fog for a sky view's companion camera. False for any other camera, which uses
		/// the level's <see cref="SourceFog"/>.
		/// </summary>
		public static bool TryGetSkyFog(Camera camera, out Color color, out Color colorSecondary,
										out Vector4 parameters, out Vector4 direction)
		{
			color = default; colorSecondary = default; parameters = default; direction = default;
			if (camera == null)
				return false;
			foreach (var sky in s_All)
			{
				if (sky == null || !sky.isActiveAndEnabled || sky.companions == null || !sky.companions.IsOwnCompanion(camera))
					continue;
				if (!sky.fogEnabled)
					return false;
				color          = sky.fogColor;
				colorSecondary = sky.fogColorSecondary;
				parameters     = new Vector4(sky.fogStart, sky.fogEnd, sky.fogMaxDensity, sky.fogBlend ? 1 : 0);
				direction      = ((Vector4)sky.fogDirection.normalized);
				return true;
			}
			return false;
		}

		static readonly int kSkyTextureID = Shader.PropertyToID("_SourceSky3D");
		static readonly int kSkyEnabledID = Shader.PropertyToID("_SourceSky3DEnabled");

		SourceViewCompanions companions;

		void OnEnable()
		{
			companions = new SourceViewCompanions("3D skybox", Pose, shadows: false);
			RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
			if (!s_All.Contains(this))
				s_All.Add(this);
		}

		void OnDisable()
		{
			RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
			s_All.Remove(this);
			companions?.Dispose();
			companions = null;
			Shader.SetGlobalFloat(kSkyEnabledID, 0);
		}

		/// <summary>
		/// The sky view's pose for an eye: the sky_camera's origin plus the eye's position divided by the scale, with the
		/// eye's rotation (CSkyboxView::DrawInternal). sky_camera's angles don't rotate the view.
		/// </summary>
		public static void SkyPose(Vector3 eye, Quaternion eyeRotation, Vector3 levelOrigin, Vector3 skyOrigin, float scale,
								   out Vector3 position, out Quaternion rotation)
		{
			position = skyOrigin + ((eye - levelOrigin) / Mathf.Max(scale, 1e-3f));
			rotation = eyeRotation;
		}

		/// <summary>
		/// Renders the sky view for a camera rendered with RenderPipeline.SubmitRenderRequest, which doesn't trigger
		/// the companions. Returns the sky view, or null when there is none.
		/// </summary>
		public RenderTexture RenderFor(Camera camera)
		{
			return companions?.RenderNow(camera);
		}

		bool Pose(Camera camera, Camera sky)
		{
			if (!isActiveAndEnabled)
				return false;
			var eye = camera.transform;
			SkyPose(eye.position, eye.rotation, level ? level.position : Vector3.zero, transform.position, scale,
					out var position, out var rotation);
			sky.transform.SetPositionAndRotation(position, rotation);
			sky.nearClipPlane = nearClipPlane;
			sky.farClipPlane = Mathf.Max(camera.farClipPlane, nearClipPlane * 2);
			return true;
		}

		// Cameras without a sky view, including the sky views themselves, show the 2D sky
		void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
		{
			var target = (companions != null && !SourceViewCompanions.IsCompanion(camera)) ? companions.TargetOf(camera) : null;
			if (target != null)
				Shader.SetGlobalTexture(kSkyTextureID, target);
			Shader.SetGlobalFloat(kSkyEnabledID, (target != null) ? 1 : 0);
		}
	}
}
