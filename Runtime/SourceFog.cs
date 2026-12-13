#if COM_UNITY_RENDER_PIPELINES_UNIVERSAL
using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace AeternumGames.Chisel.Import.Source
{
	/// <summary>
	/// Source's fog, from the map's master env_fog_controller. Linear between two distances and capped at a maximum
	/// density, which URP's own fog cannot do. Rendered by <see cref="SourceFogFeature"/>.
	/// </summary>
	/// <remarks>
	/// fog = saturate((distance - start) / (end - start)) * maxdensity (CViewRender::EnableWorldFog, viewrender.cpp).
	/// With <c>fogblend</c> set, the two colors are blended in gamma space by 0.5 * dot(forward, direction) + 0.5.
	/// When several controllers are marked master, the last one wins (CFogSystem::LevelInitPostEntity).
	/// </remarks>
	[Serializable, VolumeComponentMenu("Post-processing/Chisel/Source Fog")]
	[SupportedOnRenderPipeline(typeof(UniversalRenderPipelineAsset))]
	public sealed class SourceFog : VolumeComponent, IPostProcessComponent
	{
		[Tooltip("Fog the view the way Source's env_fog_controller does.")]
		public BoolParameter enabled = new BoolParameter(false);

		[Tooltip("fogcolor, as Source holds it: the blend and the fog itself are done on the gamma-encoded value.")]
		public ColorParameter color = new ColorParameter(new Color(0.725f, 0.906f, 1.0f), hdr: false, showAlpha: false, showEyeDropper: true);

		[Tooltip("fogcolor2: what the fog looks like facing away from the direction below. Only used when Blend is on.")]
		public ColorParameter colorSecondary = new ColorParameter(new Color(0.592f, 0.855f, 1.0f), hdr: false, showAlpha: false, showEyeDropper: true);

		[Tooltip("fogblend: blend the two colours by where the view is looking. Off in most maps, and then only the first colour is used.")]
		public BoolParameter blend = new BoolParameter(false);

		[Tooltip("fogdir, or the angles when use_angles is set: the direction the first colour is seen along.")]
		public Vector3Parameter direction = new Vector3Parameter(Vector3.forward);

		[Tooltip("fogstart, in metres: nothing nearer than this is fogged at all.")]
		public MinFloatParameter start = new MinFloatParameter(58.56f, 0.0f);

		[Tooltip("fogend, in metres: the distance at which the fog reaches its cap.")]
		public MinFloatParameter end = new MinFloatParameter(274.5f, 0.0f);

		[Tooltip("fogmaxdensity: how much of the view the fog may take at its thickest. Source's default is 1.")]
		public ClampedFloatParameter maxDensity = new ClampedFloatParameter(1.0f, 0.0f, 1.0f);

		public bool IsActive() => enabled.value && maxDensity.value > 0 && end.value > start.value;
	}
}
#endif
