using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Editors.ImportExport.Common;
using GameWorld.Core.Animation;
using Shared.Core.PackFiles;
using Shared.Core.PackFiles.Models;
using Shared.GameFormats.Animation;
using SharpGLTF.Schema2;
using SysNum = System.Numerics;

namespace Editors.ImportExport.Exporting.Exporters.RmvToGltf.Helpers
{
    public class GltfAnimationBuilder
    {
        private static readonly ILogger Logger = Logging.Create<GltfAnimationBuilder>();
        private readonly GltfAnimationMetadataContextResolver? _metadataResolver;

        public GltfAnimationBuilder(
            IPackedFileLookup? packFileLookup = null,
            GltfAnimationMetadataLookupCacheOptions? metadataCacheOptions = null,
            GltfAnimationMetadataContextResolver? metadataResolver = null)
        {
            if (metadataResolver != null)
            {
                _metadataResolver = metadataResolver;
            }
            else if (packFileLookup is IHeadlessPackFileService headlessPackFileService)
            {
                _metadataResolver = new GltfAnimationMetadataContextResolver(
                    headlessPackFileService,
                    metadataCacheOptions);
            }
        }

        public virtual void Build(AnimationFile animSkeleton, RmvToGltfExporterSettings settings, ProcessedGltfSkeleton gltfSkeleton, ModelRoot outputScene)
        {                     
            for (var animationIndex = 0; animationIndex < settings.InputAnimationFiles.Count; animationIndex++)
            {
                var animationPackFile = settings.InputAnimationFiles[animationIndex];
                var metadataSelection = settings.AnimationMetadataSelections.Count > animationIndex
                    ? settings.AnimationMetadataSelections[animationIndex]
                    : null;
                var animationName = settings.AnimationNames.Count > animationIndex
                    ? settings.AnimationNames[animationIndex]
                    : animationPackFile.Name;
                try
                {
                    var animationToExport = AnimationFile.Create(animationPackFile);
                    CreateFromTWAnim(
                        animationPackFile,
                        animationName,
                        gltfSkeleton,
                        animSkeleton,
                        animationToExport,
                        outputScene,
                        settings,
                        metadataSelection);
                }
                catch (Exception exception) when (settings.AnimationsOnly && settings.AnimationWarningSink != null)
                {
                    settings.AnimationWarningSink.Add($"{animationName}|{animationPackFile.Name}|{exception.Message}");
                }
            }
        }

        private void CreateFromTWAnim(
            PackFile animationPackFile,
            string animationName,
            ProcessedGltfSkeleton gltfSkeleton,
            AnimationFile skeletonAnimFile,
            AnimationFile animationToExport,
            ModelRoot modelRoot,
            RmvToGltfExporterSettings settings,
            GltfAnimationMetadataSelection? metadataSelection)
        {
            var doMirror = settings.MirrorMesh;
            var gameSkeleton = new GameSkeleton(skeletonAnimFile, null!);
            var animationClip = new AnimationClip(animationToExport, gameSkeleton);
            IReadOnlyList<AnimationClip.KeyFrame> frames = animationClip.DynamicFrames;

            if (_metadataResolver != null)
            {
                try
                {
                    var metadataContext = _metadataResolver.Resolve(animationPackFile, gameSkeleton, metadataSelection);
                    if (metadataContext?.HasRules == true)
                    {
                        frames = GltfAnimationMetadataProcessor.Apply(animationClip, gameSkeleton, metadataContext);
                        Logger.Here().Information(
                            "Applied SuperView animation metadata to {AnimationName}: fragment={FragmentPath}, transforms={TransformCount}, docks={DockCount}",
                            animationName,
                            metadataContext.FragmentPath,
                            metadataContext.TransformRules.Count,
                            metadataContext.DockRules.Count);
                    }
                }
                catch (Exception exception)
                {
                    Logger.Here().Warning(
                        $"Unable to apply SuperView animation metadata to '{animationName}'; exporting the raw animation. {exception.Message}");
                }
            }

            var secondsPerFrame = frames.Count == 0 ? 0 : animationClip.PlayTimeInSec / frames.Count;

            var gltfAnimation = modelRoot.CreateAnimation(animationName);
            var boneCount = frames.Count == 0 ? 0 : Math.Min(frames[0].Position.Count, gltfSkeleton.Data.Count);

            // A track that never changes is written as one key at time 0.
            var canCollapse = frames.Count > 1 && secondsPerFrame > 0;
            var constantTracks = new (bool Rotation, bool Translation, bool Scale)[boneCount];
            for (var boneIndex = 0; canCollapse && boneIndex < boneCount; boneIndex++)
            {
                // Exact comparisons: == never matches NaN, so such a track keeps all its keys.
                constantTracks[boneIndex] = (
                    frames.All(frame => frame.Rotation[boneIndex] == frames[0].Rotation[boneIndex]),
                    frames.All(frame => frame.Position[boneIndex] == frames[0].Position[boneIndex]),
                    frames.All(frame => frame.Scale[boneIndex] == frames[0].Scale[boneIndex]));
            }

            var allFrames = Enumerable.Range(0, frames.Count).ToArray();
            int[] firstFrame = [0];
            int[] TrackFrames(bool isConstant) => isConstant ? firstFrame : allFrames;

            // The clip ends at its last key, so when nothing moves one track has to keep it.
            var keepClipLength = canCollapse && constantTracks.All(x => x.Rotation && x.Translation && x.Scale);

            Dictionary<float, T> CreateTrack<T>(int[] frameIndices, Func<int, T> valueAt) =>
                frameIndices.ToDictionary(frameIndex => secondsPerFrame * frameIndex, valueAt);

            for (var boneIndex = 0; boneIndex < boneCount; boneIndex++)
            {
                var constant = constantTracks[boneIndex];
                var rotationFrames = keepClipLength && boneIndex == 0
                    ? [0, frames.Count - 1]
                    : TrackFrames(constant.Rotation);

                // Populate the bone tracks from the raw animation or from the
                // SuperView-compatible metadata-adjusted pose sequence.
                var rotationKeyFrames = CreateTrack(rotationFrames,
                    frameIndex => GlobalSceneTransforms.FlipQuaternion(frames[frameIndex].Rotation[boneIndex], doMirror));
                var translationKeyFrames = CreateTrack(TrackFrames(constant.Translation),
                    frameIndex => GlobalSceneTransforms.FlipVector(frames[frameIndex].Position[boneIndex], doMirror));
                var scaleKeyFrames = CreateTrack<SysNum.Vector3>(TrackFrames(constant.Scale),
                    frameIndex => frames[frameIndex].Scale[boneIndex]);

                var boneNode = gltfSkeleton.Data[boneIndex].Item1;
                gltfAnimation.CreateRotationChannel(boneNode, rotationKeyFrames);
                gltfAnimation.CreateTranslationChannel(boneNode, translationKeyFrames);
                gltfAnimation.CreateScaleChannel(boneNode, scaleKeyFrames);
            }
        }
    }
}
