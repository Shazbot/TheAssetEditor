using System.Numerics;
using System.Text;
using Editors.ImportExport.Common;
using Editors.ImportExport.Exporting.Exporters.RmvToGltf;
using Editors.ImportExport.Exporting.Exporters.RmvToGltf.Helpers;
using Editors.ImportExport.Importing.Importers.GltfToRmv.Helper;
using GameWorld.Core.Animation;
using Shared.Core.PackFiles;
using Shared.Core.PackFiles.Models;
using Shared.Core.PackFiles.Models.Containers;
using Shared.Core.PackFiles.Models.FileSources;
using Shared.Core.PackFiles.Utility;
using Shared.GameFormats.Animation;
using Shared.GameFormats.AnimationPack;
using Shared.GameFormats.AnimationPack.AnimPackFileTypes;
using Shared.GameFormats.AnimationPack.AnimPackFileTypes.Wh3;
using Shared.GameFormats.RigidModel.Transforms;
using SharpGLTF.Schema2;
using AnimationBinEntry = Shared.GameFormats.AnimationPack.AnimPackFileTypes.Wh3.AnimationBinEntry;

namespace Test.ImportExport.Exporting.Exporters.RmvToGlft;

public class GltfAnimationSingleKeyTests
{
    private const string SkeletonName = "test_skeleton";
    private const int FrameCount = 5;
    private const float PlayTime = 1.0f;
    private const float EndTime = PlayTime / FrameCount * (FrameCount - 1);
    private static readonly Quaternion Turned = Quaternion.CreateFromYawPitchRoll(0.4f, 0.3f, 0.2f);

    // root: moving translation, constant rotation. child: constant.
    // prop: translation that only changes on the last frame, rotation that is -q on one frame.
    private static AnimationFile MixedClip() => CreateClip(FrameCount, (bone, frame) => bone switch
    {
        0 => (new Vector3(frame, 1, 2), Turned),
        1 => (new Vector3(1, 2, 3), Turned),
        _ => (new Vector3(3, 2, frame == FrameCount - 1 ? 9 : 1), frame == 2 ? Quaternion.Negate(Turned) : Turned),
    });

    private static AnimationFile ConstantClip(int frames) => CreateClip(frames, (bone, _) => (new Vector3(bone + 1, 2, 3), Turned));

    [TestCase(false)]
    [TestCase(true)]
    public void ConstantTracksGetOneKeyAndPlayTheSame(bool mirror)
    {
        var clip = MixedClip();

        var (model, full) = Export(clip, mirror);

        var keys = KeyCounts(model);
        Assert.That(keys["root"], Is.EqualTo((1, FrameCount, 1)));
        Assert.That(keys["spine_2"], Is.EqualTo((1, 1, 1)));
        Assert.That(keys["be_prop_0"], Is.EqualTo((FrameCount, FrameCount, 1)));
        var child = model.LogicalNodes.Single(x => x.Name == "spine_2");
        var translation = model.LogicalAnimations[0].FindTranslationChannel(child)!.GetTranslationSampler().GetLinearKeys().Single();
        Assert.That(translation, Is.EqualTo((0f, GlobalSceneTransforms.FlipVector(new Vector3(1, 2, 3), mirror))));
        AssertPlaysTheSame(model, full);
        Assert.That(model.LogicalAnimations[0].Duration, Is.EqualTo(EndTime));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ClipWhereNothingMovesKeepsItsLength(bool mirror)
    {
        var (model, full) = Export(ConstantClip(FrameCount), mirror);

        var keys = KeyCounts(model);
        Assert.That(keys["root"], Is.EqualTo((2, 1, 1)));
        Assert.That(keys["spine_2"], Is.EqualTo((1, 1, 1)));
        Assert.That(keys["be_prop_0"], Is.EqualTo((1, 1, 1)));
        Assert.That(model.LogicalAnimations[0].Duration, Is.EqualTo(EndTime));
        AssertPlaysTheSame(model, full);
    }

    [Test]
    public void SingleFramePoseHasOneKeyPerTrack()
    {
        var (model, full) = Export(ConstantClip(1), mirror: true);

        Assert.That(KeyCounts(model).Values, Is.All.EqualTo((1, 1, 1)));
        Assert.That(model.LogicalAnimations[0].Duration, Is.Zero);
        AssertPlaysTheSame(model, full);
    }

    [Test]
    public void ImporterReadsTheSameAnimationBack()
    {
        var (model, full) = Export(MixedClip(), mirror: true);
        var skeleton = CreateSkeleton();

        var imported = Import(model, skeleton);
        var expected = Import(full, skeleton);

        Assert.That(imported.Header.AnimationTotalPlayTimeInSec, Is.EqualTo(expected.Header.AnimationTotalPlayTimeInSec));
        var frames = imported.AnimationParts[0].DynamicFrames;
        var expectedFrames = expected.AnimationParts[0].DynamicFrames;
        Assert.That(frames, Has.Count.EqualTo(expectedFrames.Count).And.Not.Empty);
        for (var frame = 0; frame < frames.Count; frame++)
        {
            for (var bone = 0; bone < skeleton.Bones.Length; bone++)
            {
                Assert.That((frames[frame].Transforms[bone].ToVector3() - expectedFrames[frame].Transforms[bone].ToVector3()).Length(), Is.LessThan(1e-5f));
                var rotation = frames[frame].Quaternion[bone];
                var expectedRotation = expectedFrames[frame].Quaternion[bone];
                Assert.That(Vector4.Distance(
                    new Vector4(rotation.X, rotation.Y, rotation.Z, rotation.W),
                    new Vector4(expectedRotation.X, expectedRotation.Y, expectedRotation.Z, expectedRotation.W)), Is.LessThan(1e-4f));
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TrackChangedByMetadataKeepsItsKeys(bool mirror)
    {
        // The prop is constant in the file; docking makes it follow the moving spine.
        var clip = CreateClip(FrameCount, (bone, frame) => (new Vector3(bone == 1 ? frame : bone, 2, 3), Turned));
        var container = PackFileContainer.CreatePackFile("test", null!);
        var animation = new PackFile("a.anim", new MemorySource(AnimationFile.ConvertToBytes(clip)));
        container.AddOrUpdateFile("animations\\a.anim", animation);
        container.AddOrUpdateFile("animations\\dock.anim", new PackFile("dock.anim", new MemorySource(AnimationFile.ConvertToBytes(ConstantClip(1)))));
        container.AddOrUpdateFile("animations\\a.meta", new PackFile("a.meta", new MemorySource(DockMetadata())));
        container.AddOrUpdateFile("animations\\database\\battle\\test.animpack", new PackFile("test.animpack", new MemorySource(AnimPack())));
        var service = HeadlessPackFileServiceFactory.Create([container]);
        var skeleton = new GameSkeleton(CreateSkeleton(), null!);
        var resolver = new GltfAnimationMetadataContextResolver(service);
        var context = resolver.Resolve(animation, skeleton);
        Assert.That(context?.DockRules, Has.Count.EqualTo(1));
        var frames = GltfAnimationMetadataProcessor.Apply(
            new AnimationClip(AnimationFile.Create(animation), skeleton), skeleton, context!);

        var (model, _) = Export(animation, mirror, resolver);
        var full = CreateFullTracks(frames, mirror);

        Assert.That(KeyCounts(model)["be_prop_0"].Translation, Is.EqualTo(FrameCount));
        Assert.That(KeyCounts(model)["root"], Is.EqualTo((1, 1, 1)));
        AssertPlaysTheSame(model, full);
        Assert.That(model.LogicalAnimations[0].Duration, Is.EqualTo(EndTime));
    }

    private static (ModelRoot Model, ModelRoot Full) Export(AnimationFile clip, bool mirror)
    {
        var packFile = new PackFile("a.anim", new MemorySource(AnimationFile.ConvertToBytes(clip)));
        var skeleton = new GameSkeleton(CreateSkeleton(), null!);
        var (model, _) = Export(packFile, mirror, null);
        var frames = new AnimationClip(AnimationFile.Create(packFile), skeleton).DynamicFrames;
        return (model, CreateFullTracks(frames, mirror));
    }

    private static (ModelRoot Model, ProcessedGltfSkeleton Skeleton) Export(
        PackFile animation, bool mirror, GltfAnimationMetadataContextResolver? resolver)
    {
        var skeletonFile = CreateSkeleton();
        var settings = new RmvToGltfExporterSettings(animation, [animation], "unused.glb", false, false, false, true, mirror);
        var model = ModelRoot.CreateModel();
        var skeleton = new GltfSkeletonBuilder().CreateSkeleton(skeletonFile, model, settings);
        new GltfAnimationBuilder(metadataResolver: resolver).Build(skeletonFile, settings, skeleton, model);
        return (model, skeleton);
    }

    /// <summary>A key on every frame for every track.</summary>
    private static ModelRoot CreateFullTracks(IReadOnlyList<AnimationClip.KeyFrame> frames, bool mirror)
    {
        var skeletonFile = CreateSkeleton();
        var settings = new RmvToGltfExporterSettings(null!, [], "unused.glb", false, false, false, true, mirror);
        var model = ModelRoot.CreateModel();
        var skeleton = new GltfSkeletonBuilder().CreateSkeleton(skeletonFile, model, settings);
        var animation = model.CreateAnimation("a.anim");
        var times = Enumerable.Range(0, frames.Count).ToDictionary(x => x, x => PlayTime / frames.Count * x);
        for (var bone = 0; bone < skeletonFile.Bones.Length; bone++)
        {
            var node = skeleton.Data[bone].Item1;
            animation.CreateRotationChannel(node, times.ToDictionary(x => x.Value, x => GlobalSceneTransforms.FlipQuaternion(frames[x.Key].Rotation[bone], mirror)));
            animation.CreateTranslationChannel(node, times.ToDictionary(x => x.Value, x => GlobalSceneTransforms.FlipVector(frames[x.Key].Position[bone], mirror)));
            animation.CreateScaleChannel(node, times.ToDictionary(x => x.Value, x => (Vector3)frames[x.Key].Scale[bone]));
        }
        return model;
    }

    private static void AssertPlaysTheSame(ModelRoot model, ModelRoot full)
    {
        var animation = model.LogicalAnimations.Single();
        var expected = full.LogicalAnimations.Single();
        Assert.That(animation.Name, Is.EqualTo(expected.Name));
        Assert.That(animation.Duration, Is.EqualTo(expected.Duration));
        Assert.That(
            animation.Channels.Select(x => (x.TargetNode.Name, x.TargetNodePath)),
            Is.EqualTo(expected.Channels.Select(x => (x.TargetNode.Name, x.TargetNodePath))));

        foreach (var (channel, expectedChannel) in animation.Channels.Zip(expected.Channels))
        {
            var label = $"{channel.TargetNode.Name} {channel.TargetNodePath}";
            if (channel.TargetNodePath == PropertyPath.rotation)
            {
                AssertSameTrack(
                    channel.GetRotationSampler(), expectedChannel.GetRotationSampler(),
                    // SharpGLTF's slerp scales quantized (not quite unit) quaternions between keys.
                    (actual, wanted) => (Quaternion.Normalize(actual) - Quaternion.Normalize(wanted)).Length(), label);
            }
            else
            {
                var isTranslation = channel.TargetNodePath == PropertyPath.translation;
                AssertSameTrack(
                    isTranslation ? channel.GetTranslationSampler() : channel.GetScaleSampler(),
                    isTranslation ? expectedChannel.GetTranslationSampler() : expectedChannel.GetScaleSampler(),
                    Vector3.Distance, label);
            }
        }
    }

    private static void AssertSameTrack<T>(
        IAnimationSampler<T> sampler, IAnimationSampler<T> expected, Func<T, T, float> distance, string label)
    {
        // On the frames the stored values are identical: a collapsed track repeats its first key.
        var keys = sampler.GetLinearKeys().ToDictionary(x => x.Key, x => x.Value);
        var expectedKeys = expected.GetLinearKeys().ToList();
        foreach (var (time, value) in expectedKeys)
            Assert.That(keys[keys.Count == expectedKeys.Count ? time : 0], Is.EqualTo(value), $"{label} at {time}");

        // Between the frames and past the end.
        var curve = sampler.CreateCurveSampler();
        var expectedCurve = expected.CreateCurveSampler();
        for (var sample = 0; sample <= FrameCount; sample++)
        {
            var time = PlayTime / FrameCount * (sample + 0.5f);
            Assert.That(distance(curve.GetPoint(time), expectedCurve.GetPoint(time)), Is.LessThan(1e-6f), $"{label} at {time}");
        }
    }

    private static Dictionary<string, (int Rotation, int Translation, int Scale)> KeyCounts(ModelRoot model)
    {
        var animation = model.LogicalAnimations.Single();
        return animation.Channels.Select(x => x.TargetNode).Distinct().ToDictionary(x => x.Name, node => (
            animation.FindRotationChannel(node)!.GetRotationSampler().GetLinearKeys().Count(),
            animation.FindTranslationChannel(node)!.GetTranslationSampler().GetLinearKeys().Count(),
            animation.FindScaleChannel(node)!.GetScaleSampler().GetLinearKeys().Count()));
    }

    private static AnimationFile Import(ModelRoot model, AnimationFile skeleton) =>
        AnimationBuilder.Build(new AnimationBuilderSettings(model, SkeletonName, 20, null!, ""), skeleton)!;

    private static AnimationFile CreateSkeleton()
    {
        return CreateClip(1, (_, _) => (Vector3.Zero, Quaternion.Identity));
    }

    private static AnimationFile CreateClip(int frameCount, Func<int, int, (Vector3 Position, Quaternion Rotation)> pose)
    {
        var file = new AnimationFile();
        file.Header.Version = 7;
        file.Header.SkeletonName = SkeletonName;
        file.Header.AnimationTotalPlayTimeInSec = PlayTime;
        file.Bones =
        [
            new AnimationFile.BoneInfo { Id = 0, Name = "root", ParentId = AnimationFile.BoneIndexNoParent },
            new AnimationFile.BoneInfo { Id = 1, Name = "spine_2", ParentId = 0 },
            new AnimationFile.BoneInfo { Id = 2, Name = "be_prop_0", ParentId = 0 },
        ];
        var part = new AnimationFile.AnimationPart();
        for (var bone = 0; bone < file.Bones.Length; bone++)
        {
            part.TranslationMappings.Add(new AnimationFile.AnimationBoneMapping(bone));
            part.RotationMappings.Add(new AnimationFile.AnimationBoneMapping(bone));
        }
        for (var frameIndex = 0; frameIndex < frameCount; frameIndex++)
        {
            var frame = new AnimationFile.Frame();
            for (var bone = 0; bone < file.Bones.Length; bone++)
            {
                var (position, rotation) = pose(bone, frameIndex);
                frame.Transforms.Add(new RmvVector3(position));
                frame.Quaternion.Add(new RmvVector4(rotation.X, rotation.Y, rotation.Z, rotation.W));
            }
            part.DynamicFrames.Add(frame);
        }
        file.AnimationParts.Add(part);
        return file;
    }

    private static byte[] DockMetadata()
    {
        var data = new List<byte>();
        data.AddRange(BitConverter.GetBytes(2));
        data.AddRange(BitConverter.GetBytes(1u));
        data.AddRange(CaString("DOCK_EQPT_BACK"));
        data.AddRange(BitConverter.GetBytes(10));
        data.AddRange(BitConverter.GetBytes(0f)); // start
        data.AddRange(BitConverter.GetBytes(1f)); // end
        data.AddRange(CaString(""));
        data.AddRange(BitConverter.GetBytes(0)); // id
        data.AddRange(BitConverter.GetBytes(1)); // prop bone: be_prop_0
        data.AddRange(BitConverter.GetBytes(0f)); // blend in
        data.AddRange(BitConverter.GetBytes(0f)); // blend out
        return data.ToArray();
    }

    private static byte[] CaString(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        return BitConverter.GetBytes((short)bytes.Length).Concat(bytes).ToArray();
    }

    private static byte[] AnimPack()
    {
        var database = new AnimationPackFileDatabase("test");
        var bin = new AnimationBinWh3("animations/database/battle/bin/test.bin") { SkeletonName = SkeletonName };
        foreach (var (slot, animation) in new[] { ("STAND", "animations/a.anim"), ("DOCK_EQUIPMENT_BACK", "animations/dock.anim") })
        {
            bin.AnimationTableEntries.Add(new AnimationBinEntry
            {
                AnimationId = (uint)AnimationSlotTypeHelperWh3.GetfromValue(slot).Id,
                AnimationRefs =
                [
                    new AnimationBinEntry.AnimationRef
                    {
                        AnimationFile = animation,
                        AnimationMetaFile = "animations/a.meta",
                        AnimationSoundMetaFile = string.Empty
                    }
                ]
            });
        }
        database.AddFile(bin);
        return AnimationPackSerializer.ConvertToBytes(database);
    }
}
