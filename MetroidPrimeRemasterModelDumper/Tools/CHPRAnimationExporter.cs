using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Security.Cryptography;
using DKCTF;
using RetroStudioPlugin.Files.FileData;
using SharpGLTF.Schema2;

namespace EvilWithin2Tool
{
    /// <summary>
    /// Bakes CHPR CompStream poses onto the named skeleton nodes in an already-exported glTF.
    /// Rotation tracks include native 60 Hz update samples because the game uses normalized
    /// quaternion interpolation while glTF LINEAR rotation channels use spherical interpolation.
    /// Translation and scale retain their original source key times because their native
    /// interpolation is linear.
    /// </summary>
    public static class CHPRAnimationExporter
    {
        // The game advances its native animation clock on a 60 Hz update tick.
        // CompStream frame positions are exported directly at nativeFrame / mFrameRate / 60.
        private const float NativeTimeUnitsPerSecond = 60.0f;
        private const int MaxExportKeyframesPerClip = 200000;
        private const string AnimationScopeNote =
            "Limitations: only CompStream skeletal TRS channels are baked. Rotation includes native 60 Hz " +
            "update samples; translation and scale retain original channel key times. Sequence/Grid blending, " +
            "Pose.Floats/Ints/Flags, active-movement runtime application, events/actions/transitions/fades, " +
            "and additive-clip blending are not represented; additive clips are explicitly skipped.";
        // Keep glTF binary buffers below the 2 GiB merge limit while preserving a single rig and animation file.
        private const int MaxGltfBufferSizeBytes = 512 * 1024 * 1024;
        // Raw diagnostics are written beside the glTF, never mixed into the normal export path.
        private const int MaxDiagnosticHexBytes = 96;
        private const int MaxDiagnosticPoseEntries = 128;
        private const int MaxDiagnosticOpcodeLinesPerStream = 5000;

        private sealed class BoneTrack
        {
            public CHPR.BoneData Bone;
            public Node Node;
            public Vector3 BindTranslation;
            public Quaternion BindRotation;
            public Vector3 BindScale;
            public SortedDictionary<float, Vector3> Translation = new SortedDictionary<float, Vector3>();
            public SortedDictionary<float, Quaternion> Rotation = new SortedDictionary<float, Quaternion>();
            public SortedDictionary<float, Vector3> Scale = new SortedDictionary<float, Vector3>();
            public bool HasAnimationData;
        }

        /// <summary>
        /// Adds every successfully parsed CompStream animation in <paramref name="chpr"/> to
        /// an existing glTF file. The model must already contain nodes named like CHPR bones.
        /// Returns false without changing the file if no usable animation channels were found.
        /// </summary>
        public static bool AppendToGltf(string gltfPath, CHPR chpr, out string report)
        {
            return AppendToGltf(gltfPath, chpr, 0, out report);
        }

        public static bool AppendToGltf(string gltfPath, CHPR chpr, int characterInfoIndex, out string report)
        {
            bool diagnosticsEnabled = CHPR.DiagnosticsEnabled;
            report = string.Empty;
            if (string.IsNullOrWhiteSpace(gltfPath))
            {
                report = "No glTF path was provided.";
                return false;
            }
            if (!File.Exists(gltfPath))
            {
                report = $"glTF file was not produced, so animation channels were not appended: {gltfPath}";
                return false;
            }
            if (chpr == null || chpr.CharacterInfos.Count == 0)
            {
                report = "CHPR has no parsed CharacterInfo skeleton.";
                return false;
            }
            if (characterInfoIndex < 0 || characterInfoIndex >= chpr.CharacterInfos.Count)
            {
                report = $"CharacterInfo index {characterInfoIndex} is outside the parsed CHPR range (0..{chpr.CharacterInfos.Count - 1}).";
                return false;
            }

            CHPR.CharacterInfo characterInfo = chpr.CharacterInfos[characterInfoIndex];
            List<CHPR.AnimationArrayEntry> animationEntries = chpr.animations
                .Where(entry => entry.CharacterInfoIndex == characterInfoIndex)
                .ToList();

            string outputDirectory = Path.GetDirectoryName(gltfPath) ?? string.Empty;
            string diagnosticsPath = Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(gltfPath) + "_Diagnostics.txt");
            string rawDiagnosticsDirectory = Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(gltfPath) + "_RawDiagnostics");
            var diagnostics = new StringBuilder();
            diagnostics.AppendLine("CHPR CompStream Animation Diagnostics");
            diagnostics.AppendLine($"GeneratedUtc: {DateTime.UtcNow:O}");
            diagnostics.AppendLine($"SharedAnimationGltf: {gltfPath}");
            diagnostics.AppendLine($"CharacterInfoIndex: {characterInfoIndex}; animationEntries={animationEntries.Count}");
            diagnostics.AppendLine(AnimationScopeNote);
            diagnostics.AppendLine("Purpose: capture CompStream bytes, sampling-bytecode interpretation, sampled output values, and mapped CHPR pose addresses.");
            diagnostics.AppendLine("RawCompStream files contain the parsed CompStream byte array supplied to this decoder, not a separately re-read or re-decompressed file.");
            diagnostics.AppendLine("Pose snapshots show decoded Pose.Transforms results; they are not direct snapshots of internal allocation bytes before/after each native handler write.");
            diagnostics.AppendLine("Important: lower-16-bit candidate comparisons in this file are diagnostic-only; they do not change animation mapping.");
            diagnostics.AppendLine();

            // Keep the legacy PoseAddress list for diagnostics only.
            // CompStream destination mapping will use AnimContext.NodeSet instead.
            var bonesWithAddresses = characterInfo.Bones
                .Where(b => b.PoseAddress >= 0)
                .ToList();

            CHPR.SNodeSet animationNodeSet = characterInfo.AnimContext?.NodeSet;

            if (animationNodeSet?.NodeIDs == null ||
                animationNodeSet.NodeIDs.Length == 0 ||
                characterInfo.NamePool == null)
            {
                diagnostics.AppendLine(
                    $"SkeletonBones={characterInfo.Bones.Count}; " +
                    $"BonesWithPoseAddress={bonesWithAddresses.Count}; " +
                    $"AnimContextNodeIDs={animationNodeSet?.NodeIDs?.Length ?? 0}; " +
                    $"HasNamePool={characterInfo.NamePool != null}.");

                diagnostics.AppendLine(
                    "Cannot map CompStream destinations: AnimContext.NodeSet or NamePool is unavailable.");

                SaveDiagnosticsFile(diagnosticsPath, diagnostics);

                report = "Cannot map CompStream animation destinations because the parsed " +
                    "AnimContext.NodeSet or NamePool is unavailable." +
                    (diagnosticsEnabled ? $" Diagnostics: {diagnosticsPath}" : string.Empty);

                return false;
            }

            Console.WriteLine(
                $"[CHPR] Animation export node set: skeletonBones={characterInfo.Bones.Count}, " +
                $"legacyPoseAddresses={bonesWithAddresses.Count}, " +
                $"animNodeSetEntries={animationNodeSet.NodeIDs.Length}.");

            List<float[]> constantPools = BuildConstantPools(characterInfo);
            Console.WriteLine($"[CHPR] Opening shared animation target: {gltfPath}");
            Stopwatch totalTimer = Stopwatch.StartNew();

            ModelRoot model;
            try
            {
                model = ModelRoot.Load(gltfPath);
                Console.WriteLine($"[CHPR] Shared animation target loaded: nodes={model.LogicalNodes.Count()}, " +
                    $"constantPools={constantPools.Count}, parsedClips={animationEntries.Count(a => a.CompStreamClip != null)}.");
            }
            catch (Exception ex)
            {
                diagnostics.AppendLine($"ERROR reopening shared glTF: {ex.GetType().Name}: {ex.Message}");
                SaveDiagnosticsFile(diagnosticsPath, diagnostics);
                report = $"Could not reopen exported glTF to add animation: {ex.GetType().Name}: {ex.Message}." +
                    (diagnosticsEnabled ? $" Diagnostics: {diagnosticsPath}" : string.Empty);
                return false;
            }

            var tracksByAddress = BuildAnimationNodeSetTracks(characterInfo, model.LogicalNodes, diagnostics, out int nodeMatches);

            if (nodeMatches == 0)
            {
                diagnostics.AppendLine("ERROR: No mapped CHPR bone names matched nodes in the glTF.");
                SaveDiagnosticsFile(diagnosticsPath, diagnostics);
                report = $"Found {bonesWithAddresses.Count} mapped CHPR bones, but none matched a node name in the glTF." +
                    (diagnosticsEnabled ? $" Diagnostics: {diagnosticsPath}" : string.Empty);
                return false;
            }

            Console.WriteLine($"[CHPR] Shared animation target mapping complete: matchedBoneNodes={nodeMatches}, " +
                $"mappedAddressGroups={tracksByAddress.Count}. Beginning clip sampling.");

            int animationsAdded = 0;
            int channelsAdded = 0;
            int clipsSkipped = 0;
            var warnings = new List<string>();

            int unsupportedTypeCount = animationEntries.Count(entry =>
                entry.AnimationType.HasValue && entry.AnimationType.Value != CHPR.SBaseInfo.AnimType.CompStream);
            int compStreamParseFailureCount = animationEntries.Count(entry =>
                entry.AnimationType == CHPR.SBaseInfo.AnimType.CompStream && entry.CompStreamClip == null);
            int additiveAnimationCount = animationEntries.Count(entry => entry.IsAdditive);
            if (unsupportedTypeCount > 0)
                warnings.Add($"{unsupportedTypeCount} Sequence/Grid animation(s) were parsed but are not exported.");
            if (compStreamParseFailureCount > 0)
                warnings.Add($"{compStreamParseFailureCount} CompStream animation(s) could not be parsed.");
            if (additiveAnimationCount > 0)
                warnings.Add($"{additiveAnimationCount} additive animation(s) were identified from native CAnim base-info and skipped because additive pose composition is not implemented.");

            for (int entryIndex = 0; entryIndex < animationEntries.Count; entryIndex++)
            {
                CHPR.AnimationArrayEntry entry = animationEntries[entryIndex];
                CHPRCompStreamAnimation.ParsedClip clip = entry.CompStreamClip;
                if (clip == null || clip.FrameCount == 0)
                {
                    if (!string.IsNullOrWhiteSpace(entry.UnsupportedReason))
                        warnings.Add($"entry {entryIndex} (CharacterInfo {characterInfoIndex}, slot {entry.OutputSlot}, name=\"{entry.GameAnimationName}\"): {entry.UnsupportedReason}");
                    continue;
                }

                if (entry.IsAdditive)
                {
                    clipsSkipped++;
                    string additiveWarning = $"entry {entryIndex}, slot {entry.OutputSlot}, name=\"{entry.GameAnimationName}\": native additive clip; skipped because the native additive pose-composition rule is not implemented.";
                    warnings.Add(additiveWarning);
                    if (diagnosticsEnabled)
                        diagnostics.AppendLine($"SKIPPED ADDITIVE CLIP entry={entryIndex}; slot={entry.OutputSlot}; name=\"{entry.GameAnimationName}\"; reason=native additive composition is not implemented.");
                    continue;
                }

                if (clip.FrameCount > 100000)
                {
                    clipsSkipped++;
                    warnings.Add($"entry {entryIndex}: frame count {clip.FrameCount} exceeds the safety limit");
                    continue;
                }

                if (!IsFinite(clip.FrameRate) || clip.FrameRate <= 0.0f)
                {
                    clipsSkipped++;
                    string rateWarning = $"entry {entryIndex}, slot {entry.OutputSlot}: invalid native CompStream frame rate {clip.FrameRate}.";
                    warnings.Add(rateWarning);
                    if (diagnosticsEnabled)
                        diagnostics.AppendLine($"SKIPPED CLIP entry={entryIndex}; reason={rateWarning}");
                    continue;
                }

                float nativeDurationFrames = clip.FrameCount <= 1
                    ? 0.0f
                    : (clip.FrameCount - 1) / clip.FrameRate;
                float durationSeconds = nativeDurationFrames / NativeTimeUnitsPerSecond;

                Stopwatch clipTimer = Stopwatch.StartNew();
                string gameNameForLog = entry.GameAnimationName ?? "(unresolved)";
                Console.WriteLine($"[CHPR] Clip {entryIndex + 1}/{animationEntries.Count} " +
                    $"(slot={entry.OutputSlot}, name=\"{gameNameForLog}\", entry={entryIndex}): beginning native update/keyframe export, " +
                    $"authoredFrames={clip.FrameCount}, nativeFrameRate={clip.FrameRate:G9}, " +
                    $"nativeDuration={nativeDurationFrames:G9} ticks, duration={durationSeconds:G9}s, streams={clip.Streams.Count}.");

                var player = CHPRCompStreamAnimation.CreatePlayer(clip);
                var clipTracksByAddress = new Dictionary<int, List<BoneTrack>>();

                diagnostics.AppendLine();
                diagnostics.AppendLine($"CLIP entry={entryIndex}; slot={entry.OutputSlot}; name=\"{gameNameForLog}\";");
                diagnostics.AppendLine($"  isAdditive={entry.IsAdditive}; authoredFrameCount={clip.FrameCount}; " +
                    $"nativeFrameRate={clip.FrameRate.ToString("G9", System.Globalization.CultureInfo.InvariantCulture)}; " +
                    $"nativeDurationFrames={nativeDurationFrames.ToString("G9", System.Globalization.CultureInfo.InvariantCulture)}; " +
                    $"durationSecondsAt60Hz={durationSeconds.ToString("G9", System.Globalization.CultureInfo.InvariantCulture)}; " +
                    $"nativeTimeUnitsPerSecond={NativeTimeUnitsPerSecond:G0}; streams={clip.Streams.Count}; " +
                    $"outputSlotMask=0x{clip.OutputSlotMask:X12}; " +
                    $"declaredGroups={clip.DeclaredGroupCount}; parsedGroups={clip.ParsedGroupCount}; " +
                    $"declaredMoves={clip.DeclaredMoveCount}; parsedMoves={clip.ParsedMoveCount}; " +
                    $"headerSize=0x{clip.HeaderSize:X}; descriptorOffset=0x{clip.DescriptorOffset:X}; " +
                    $"bitstreamOffset=0x{clip.BitstreamOffset:X}; totalSize=0x{clip.TotalSize:X}.");
                if (diagnosticsEnabled)
                {
                    try
                    {
                        AppendRawCompStreamDiagnostics(
                            diagnostics, rawDiagnosticsDirectory, entryIndex, entry.OutputSlot,
                            gameNameForLog, clip);
                    }
                    catch (Exception diagnosticsEx)
                    {
                        diagnostics.AppendLine($"  Raw CompStream dump failed without affecting export: {diagnosticsEx.GetType().Name}: {diagnosticsEx.Message}");
                        Console.WriteLine($"[CHPR] Raw CompStream dump failed; continuing export: {diagnosticsEx.GetType().Name}: {diagnosticsEx.Message}");
                    }
                    try
                    {
                        AppendSamplingBytecodeListings(diagnostics, clip);
                    }
                    catch (Exception diagnosticsEx)
                    {
                        diagnostics.AppendLine($"  Sampling-bytecode listing failed without affecting export: {diagnosticsEx.GetType().Name}: {diagnosticsEx.Message}");
                    }
                }

                Dictionary<int, List<int>> bytecodeDestinationsByStream = new Dictionary<int, List<int>>();
                if (diagnosticsEnabled)
                {
                    try
                    {
                        bytecodeDestinationsByStream = AppendStreamDestinationDiagnostics(diagnostics, clip);
                    }
                    catch (Exception diagnosticsEx)
                    {
                        diagnostics.AppendLine($"  Stream destination diagnostics failed without affecting export: {diagnosticsEx.GetType().Name}: {diagnosticsEx.Message}");
                        Console.WriteLine($"[CHPR] Stream destination diagnostics failed; continuing export: {diagnosticsEx.GetType().Name}: {diagnosticsEx.Message}");
                    }
                }

                try
                {
                    // Collect each channel's encoded keyframe positions before sampling.
                    // The first pose then includes the complete per-property source timeline.
                    player.PrepareKeyframeTimeline();
                    CHPRCompStreamAnimation.Pose firstPose = player.Sample(0.0f, constantPools);
                    if (diagnosticsEnabled)
                    {
                        TryAppendSampledOutputValueDiagnostics(diagnostics, 0, firstPose);
                        try
                        {
                            AppendNodeSetOutputDiagnostics(diagnostics, firstPose, bytecodeDestinationsByStream, tracksByAddress);
                        }
                        catch (Exception diagnosticsEx)
                        {
                            diagnostics.AppendLine($"  Frame-zero destination diagnostics failed without affecting bake: {diagnosticsEx.GetType().Name}: {diagnosticsEx.Message}");
                            Console.WriteLine($"[CHPR] Frame-zero destination diagnostics failed; continuing bake: {diagnosticsEx.GetType().Name}: {diagnosticsEx.Message}");
                        }

                        try
                        {
                            AppendTransformBindingCandidateDiagnostics(
                                diagnostics, characterInfo, firstPose);
                        }
                        catch (Exception diagnosticsEx)
                        {
                            diagnostics.AppendLine(
                                $"Transform binding diagnostics failed without affecting bake: " +
                                $"{diagnosticsEx.GetType().Name}: {diagnosticsEx.Message}");
                        }
                    }

                    var keyframesByAddress = new Dictionary<int, CHPRCompStreamAnimation.TransformKeyframes>();
                    var clipKeyframeFrames = new SortedSet<float>();
                    var keyframeTimeSeconds = new Dictionary<float, float>();
                    float terminalFrame = Math.Max(0, clip.FrameCount - 1);
                    int nativeRotationUpdateSamples = 0;

                    foreach (int poseAddress in firstPose.Transforms.Keys)
                    {
                        if (!tracksByAddress.TryGetValue(poseAddress, out List<BoneTrack> addressTracks))
                            continue;

                        clipTracksByAddress.Add(poseAddress, addressTracks);

                        if (!firstPose.TransformKeyframes.TryGetValue(
                            poseAddress, out CHPRCompStreamAnimation.TransformKeyframes sourceKeyframes))
                        {
                            sourceKeyframes = new CHPRCompStreamAnimation.TransformKeyframes();
                            sourceKeyframes.Rotation.Add(0);
                            sourceKeyframes.Scale.Add(0);
                            sourceKeyframes.Translation.Add(0);
                        }

                        // Add a terminal hold key only when the final encoded key for
                        // a property occurs before the clip ends. This preserves clip
                        // duration without inserting intermediate samples.
                        EnsureTerminalHoldKey(sourceKeyframes.Rotation, terminalFrame);
                        EnsureTerminalHoldKey(sourceKeyframes.Scale, terminalFrame);
                        EnsureTerminalHoldKey(sourceKeyframes.Translation, terminalFrame);

                        keyframesByAddress.Add(poseAddress, sourceKeyframes);
                        foreach (float frame in sourceKeyframes.Rotation)
                        {
                            clipKeyframeFrames.Add(frame);
                            keyframeTimeSeconds[frame] =
                                frame / (NativeTimeUnitsPerSecond * clip.FrameRate);
                        }
                        foreach (float frame in sourceKeyframes.Scale)
                        {
                            clipKeyframeFrames.Add(frame);
                            keyframeTimeSeconds[frame] =
                                frame / (NativeTimeUnitsPerSecond * clip.FrameRate);
                        }
                        foreach (float frame in sourceKeyframes.Translation)
                        {
                            clipKeyframeFrames.Add(frame);
                            keyframeTimeSeconds[frame] =
                                frame / (NativeTimeUnitsPerSecond * clip.FrameRate);
                        }

                        foreach (BoneTrack track in addressTracks)
                        {
                            track.Translation.Clear();
                            track.Rotation.Clear();
                            track.Scale.Clear();
                            track.HasAnimationData = false;
                        }
                    }

                    // The native graph advances its animation clock in 60 Hz update units.
                    // CAnimCompStreamInst::Advance adds mFrameRate per update (quantized to
                    // 1/1024), so capture each evaluated update position for rotations. This
                    // preserves the native nlerp/two-step quaternion results at game update times.
                    double nativeUpdateCount = nativeDurationFrames;
                    if (nativeUpdateCount > MaxExportKeyframesPerClip)
                        throw new InvalidDataException(
                            $"Clip requires {nativeUpdateCount:G9} native update samples, exceeding the export safety limit of {MaxExportKeyframesPerClip}.");

                    int nativeUpdateLimit = (int)Math.Ceiling(nativeUpdateCount);
                    float nativeUpdatePosition = 0.0f;
                    for (int updateIndex = 1; updateIndex < nativeUpdateLimit; updateIndex++)
                    {
                        nativeUpdatePosition = (float)(int)(
                            (nativeUpdatePosition + clip.FrameRate) * 1024.0f + 0.5f) * 0.0009765625f;
                        if (nativeUpdatePosition >= terminalFrame)
                            break;

                        if (clipKeyframeFrames.Add(nativeUpdatePosition))
                            nativeRotationUpdateSamples++;
                        keyframeTimeSeconds[nativeUpdatePosition] =
                            updateIndex / NativeTimeUnitsPerSecond;
                    }

                    if (clipKeyframeFrames.Count == 0)
                    {
                        clipKeyframeFrames.Add(0.0f);
                        keyframeTimeSeconds[0.0f] = 0.0f;
                    }
                    keyframeTimeSeconds[terminalFrame] = durationSeconds;
                    if (clipKeyframeFrames.Count > MaxExportKeyframesPerClip)
                        throw new InvalidDataException(
                            $"Clip requires {clipKeyframeFrames.Count} source/update sample positions, exceeding the export safety limit of {MaxExportKeyframesPerClip}.");

                    if (diagnosticsEnabled)
                    {
                        int rotationKeyCount = keyframesByAddress.Values.Sum(value => value.Rotation.Count);
                        int scaleKeyCount = keyframesByAddress.Values.Sum(value => value.Scale.Count);
                        int translationKeyCount = keyframesByAddress.Values.Sum(value => value.Translation.Count);
                        diagnostics.AppendLine(
                            $"  NATIVE UPDATE / SOURCE-KEY EXPORT: uniqueSamplePositions={clipKeyframeFrames.Count}; " +
                            $"rotationSourceKeys={rotationKeyCount}; nativeRotationUpdateSamples={nativeRotationUpdateSamples}; " +
                            $"scaleSourceKeys={scaleKeyCount}; translationSourceKeys={translationKeyCount}; " +
                            $"nativeTimeUnitsPerSecond={NativeTimeUnitsPerSecond:G0}; " +
                            "rotations are evaluated at native update positions; translation/scale are written at source key times plus terminal holds.");
                    }

                    if (clipTracksByAddress.Count == 0)
                    {
                        // Extra decoded pose checkpoints are diagnostics only.
                        if (diagnosticsEnabled)
                        {
                            int diagnosticMidFrame = (clip.FrameCount - 1) / 2;
                            int diagnosticLastFrame = clip.FrameCount - 1;
                            if (diagnosticMidFrame > 0)
                            {
                                CHPRCompStreamAnimation.Pose midPose = player.Sample(diagnosticMidFrame, constantPools);
                                TryAppendSampledOutputValueDiagnostics(diagnostics, diagnosticMidFrame, midPose);
                            }
                            if (diagnosticLastFrame > 0 && diagnosticLastFrame != diagnosticMidFrame)
                            {
                                CHPRCompStreamAnimation.Pose lastPose = player.Sample(diagnosticLastFrame, constantPools);
                                TryAppendSampledOutputValueDiagnostics(diagnostics, diagnosticLastFrame, lastPose);
                            }
                            diagnostics.AppendLine("  BakeDecision: skipped because no frame-zero transform destination exactly matched an exported rig-node pose address.");
                        }

                        clipsSkipped++;
                        Console.WriteLine($"[CHPR] Clip {entryIndex + 1}/{animationEntries.Count} " +
                            $"(slot={entry.OutputSlot}): no frame-zero pose addresses matched exported rig nodes; " +
                            $"skipping after {clipTimer.Elapsed.TotalSeconds:0.00}s.");
                        continue;
                    }

                    int progressInterval = Math.Max(1, clipKeyframeFrames.Count / 10);
                    int sampleIndex = 0;
                    foreach (float sourceFrame in clipKeyframeFrames)
                    {
                        // Evaluate at every encoded source key position and native update
                        // position. Rotation is written at every position to preserve the
                        // game's quaternion interpolation at its 60 Hz update samples.
                        float clipFrameTime = sourceFrame;
                        if (!keyframeTimeSeconds.TryGetValue(clipFrameTime, out float timeSeconds))
                            timeSeconds = clipFrameTime /
                                (NativeTimeUnitsPerSecond * clip.FrameRate);
                        CHPRCompStreamAnimation.Pose pose =
                            sourceFrame == 0 ? firstPose : player.Sample(clipFrameTime, constantPools);

                        if (diagnosticsEnabled &&
                            (sampleIndex == clipKeyframeFrames.Count / 2 || sampleIndex + 1 == clipKeyframeFrames.Count))
                            TryAppendSampledOutputValueDiagnostics(diagnostics, clipFrameTime, pose);

                        foreach (KeyValuePair<int, List<BoneTrack>> addressTracks in clipTracksByAddress)
                        {
                            pose.Transforms.TryGetValue(addressTracks.Key, out float[] sample);
                            keyframesByAddress.TryGetValue(
                                addressTracks.Key, out CHPRCompStreamAnimation.TransformKeyframes sourceKeyframes);

                            bool writeRotation = true;
                            bool writeScale = sourceKeyframes != null && sourceKeyframes.Scale.BinarySearch(sourceFrame) >= 0;
                            bool writeTranslation = sourceKeyframes != null && sourceKeyframes.Translation.BinarySearch(sourceFrame) >= 0;

                            foreach (BoneTrack track in addressTracks.Value)
                            {
                                if (sample != null && HasAnyFiniteValue(sample))
                                    track.HasAnimationData = true;

                                ApplySample(track, sample, out Vector3 translation, out Quaternion rotation, out Vector3 scale);
                                if (writeTranslation)
                                    track.Translation[timeSeconds] = translation;
                                if (writeRotation)
                                    track.Rotation[timeSeconds] = rotation;
                                if (writeScale)
                                    track.Scale[timeSeconds] = scale;
                            }
                        }

                        if (sampleIndex == 0 || sampleIndex + 1 == clipKeyframeFrames.Count ||
                            (sampleIndex + 1) % progressInterval == 0)
                        {
                            Console.WriteLine($"[CHPR] Clip {entryIndex + 1}/{animationEntries.Count} " +
                                $"(slot={entry.OutputSlot}): exported native/source sample {sampleIndex + 1}/{clipKeyframeFrames.Count} " +
                                $"(clipFrame={clipFrameTime:G6}, time={timeSeconds:G6}s); " +
                                $"activeAddresses={clipTracksByAddress.Count}, elapsed={clipTimer.Elapsed.TotalSeconds:0.00}s.");
                        }

                        sampleIndex++;
                    }

                    List<BoneTrack> tracksWithData = clipTracksByAddress.Values
                        .SelectMany(addressTracks => addressTracks)
                        .Where(track => track.HasAnimationData)
                        .ToList();
                    int clipChannelCount = tracksWithData.Count * 3;
                    if (clipChannelCount == 0)
                    {
                        clipsSkipped++;
                        if (diagnosticsEnabled)
                            diagnostics.AppendLine("  BakeDecision: skipped because sampled frames produced no finite mapped transforms.");
                        Console.WriteLine($"[CHPR] Clip {entryIndex + 1}/{animationEntries.Count} " +
                            $"(slot={entry.OutputSlot}): sampled successfully but produced no finite mapped transforms; " +
                            $"elapsed={clipTimer.Elapsed.TotalSeconds:0.00}s.");
                        continue;
                    }

                    string animationName = BuildAnimationName(entry, entryIndex);
                    Animation animation = model.CreateAnimation(animationName);

                    Console.WriteLine($"[CHPR] Clip {entryIndex + 1}/{animationEntries.Count} " +
                        $"(slot={entry.OutputSlot}): creating {clipChannelCount} channels across {tracksWithData.Count} nodes.");

                    foreach (BoneTrack track in tracksWithData)
                    {
                        animation.CreateTranslationChannel(track.Node, track.Translation, linear: true);
                        animation.CreateRotationChannel(track.Node, track.Rotation, linear: true);
                        animation.CreateScaleChannel(track.Node, track.Scale, linear: true);
                    }

                    animationsAdded++;
                    channelsAdded += clipChannelCount;
                    if (diagnosticsEnabled)
                        diagnostics.AppendLine($"  BakeDecision: baked; exactMatchedDestinations={clipTracksByAddress.Count}; " +
                            $"animatedBoneNodes={tracksWithData.Count}; channels={clipChannelCount}.");
                    Console.WriteLine($"[CHPR] Clip {entryIndex + 1}/{animationEntries.Count} " +
                        $"(slot={entry.OutputSlot}): baked successfully in {clipTimer.Elapsed.TotalSeconds:0.00}s.");
                }
                catch (Exception ex)
                {
                    clipsSkipped++;
                    string warning = $"entry {entryIndex}, slot {entry.OutputSlot}: {ex.GetType().Name}: {ex.Message}";
                    warnings.Add(warning);
                    if (diagnosticsEnabled)
                        diagnostics.AppendLine($"  BakeDecision: ERROR {ex.GetType().Name}: {ex.Message}");
                    Console.WriteLine($"[CHPR] Clip {entryIndex + 1}/{animationEntries.Count} " +
                        $"(slot={entry.OutputSlot}) failed after {clipTimer.Elapsed.TotalSeconds:0.00}s: " +
                        $"{ex.GetType().Name}: {ex.Message}");
                }
            }

            if (diagnosticsEnabled)
            {
                diagnostics.AppendLine();
                diagnostics.AppendLine($"BAKE SUMMARY: clipsWithCompStream={animationEntries.Count(a => a.CompStreamClip != null)}; " +
                    $"additiveClipsSkipped={additiveAnimationCount}; animationsAdded={animationsAdded}; " +
                    $"channelsAdded={channelsAdded}; skippedClips={clipsSkipped}; " +
                    $"matchedBoneNodes={nodeMatches}; mappedFullAddressGroups={tracksByAddress.Count}.");
            }

            if (animationsAdded == 0)
            {
                if (diagnosticsEnabled)
                {
                    diagnostics.AppendLine("FinalOutcome: no animation clips produced mapped glTF channels; the glTF was not changed by animation baking.");
                    SaveDiagnosticsFile(diagnosticsPath, diagnostics);
                    Console.WriteLine($"[CHPR] Animation diagnostic summary: mappedBones={bonesWithAddresses.Count}, " +
                        $"matchedRigNodes={nodeMatches}, mappedFullAddressGroups={tracksByAddress.Count}, " +
                        $"animationsAdded=0; details={diagnosticsPath}.");
                }
                report = $"CharacterInfo {characterInfoIndex}: no CompStream clips produced mapped glTF channels. Matched skeleton nodes={nodeMatches}; " +
                    $"CompStream clips={animationEntries.Count(a => a.CompStreamClip != null)}; skipped={clipsSkipped}. {AnimationScopeNote}" +
                    (diagnosticsEnabled ? $" Diagnostics: {diagnosticsPath}." : string.Empty);
                if (warnings.Count > 0)
                    report += " " + string.Join(" | ", warnings.Take(4));
                return false;
            }

            Console.WriteLine($"[CHPR] Baking complete; saving shared animation glTF with " +
                $"{animationsAdded} animation(s) and {channelsAdded} channel(s).");

            try
            {
                Console.WriteLine($"[CHPR] Saving shared animation glTF using binary buffer chunks capped at {MaxGltfBufferSizeBytes / (1024 * 1024)} MiB.");
                model.SaveGLTF(gltfPath, new WriteSettings
                {
                    MergeBuffers = true,
                    BuffersMaxSize = MaxGltfBufferSizeBytes
                });
                totalTimer.Stop();
                Console.WriteLine($"[CHPR] Shared animation glTF saved: {gltfPath} " +
                    $"(elapsed={totalTimer.Elapsed.TotalSeconds:0.00}s).");
            }
            catch (Exception ex)
            {
                if (diagnosticsEnabled)
                {
                    diagnostics.AppendLine($"FinalOutcome: channels were built, but glTF save failed: {ex.GetType().Name}: {ex.Message}");
                    SaveDiagnosticsFile(diagnosticsPath, diagnostics);
                }
                report = $"Animation channels were built, but glTF save failed: {ex.GetType().Name}: {ex.Message}." +
                    (diagnosticsEnabled ? $" Diagnostics: {diagnosticsPath}" : string.Empty);
                return false;
            }

            if (diagnosticsEnabled)
            {
                diagnostics.AppendLine($"FinalOutcome: saved shared animation glTF successfully; animationsAdded={animationsAdded}; channelsAdded={channelsAdded}.");
                SaveDiagnosticsFile(diagnosticsPath, diagnostics);
                Console.WriteLine($"[CHPR] Animation diagnostic summary: mappedBones={bonesWithAddresses.Count}, " +
                    $"matchedRigNodes={nodeMatches}, mappedFullAddressGroups={tracksByAddress.Count}, " +
                    $"animationsAdded={animationsAdded}, channelsAdded={channelsAdded}; details={diagnosticsPath}.");
            }

            report = $"CharacterInfo {characterInfoIndex}: added {animationsAdded} animation(s), {channelsAdded} channels, and matched {nodeMatches} bone nodes " +
                $"using sparse source keyframes and the native 60 Hz timing scale; skipped {clipsSkipped} CompStream clips; " +
                $"elapsed={totalTimer.Elapsed.TotalSeconds:0.00}s. " +
                AnimationScopeNote +
                (diagnosticsEnabled ? $" Diagnostics: {diagnosticsPath}." : string.Empty);
            if (warnings.Count > 0)
                report += " Warnings: " + string.Join(" | ", warnings.Take(4));
            return true;
        }


        /// <summary>
        /// Converts an SNodeSet partial ID into the destination address used
        /// by the CompStream sampling bytecode:
        ///     partial ID = lane + element * 0x20
        ///     destination = lane + element * 0x40
        /// The low five bits are the lane; the remaining bits are the element.
        /// </summary>
        private static int EncodePoseDestination(ushort partialId)
        {
            int lane = partialId & 0x1F;
            int element = partialId >> 5;
            return lane | (element << 6);
        }

        private static Dictionary<int, List<BoneTrack>> BuildAnimationNodeSetTracks(
            CHPR.CharacterInfo characterInfo,
            IEnumerable<Node> gltfNodes,
            StringBuilder diagnostics,
            out int nodeMatches)
        {
            var tracksByAddress = new Dictionary<int, List<BoneTrack>>();
            nodeMatches = 0;

            int unresolvedNameCount = 0;
            int missingGltfNodeCount = 0;
            int missingBoneDataCount = 0;
            int ambiguousAddressCount = 0;
            int ambiguousGltfNameCount = 0;

            if (characterInfo?.AnimContext?.NodeSet?.NodeIDs == null ||
                characterInfo.NamePool == null)
            {
                diagnostics.AppendLine(
                    "NODESET MAP ERROR: AnimContext.NodeSet.NodeIDs or NamePool is unavailable.");
                return tracksByAddress;
            }

            CHPR.SNodeSet nodeSet = characterInfo.AnimContext.NodeSet;

            // Retain all nodes sharing a name so duplicates can be rejected safely.
            var gltfNodesByName = (gltfNodes ?? Enumerable.Empty<Node>())
                .Where(n => n != null && !string.IsNullOrWhiteSpace(n.Name))
                .GroupBy(n => n.Name, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.ToList(),
                    StringComparer.Ordinal);

            // Index parsed CHPR bones by name.
            var bonesByName = characterInfo.Bones
                .Where(b => !string.IsNullOrWhiteSpace(b.Name))
                .GroupBy(b => b.Name, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.ToList(),
                    StringComparer.Ordinal);

            // NodeSet stores a partial ID using a five-bit lane and 0x20-byte
            // element units. CompStream sampling destinations use the same lane
            // but 0x40-byte element units. Re-encode each partial ID before
            // looking up the pose destination.
            //
            // This conversion is validated by the supplied sample: partial ID
            // 0x00A0 (cinematic_root.anchorBlend) maps to destination 0x0140,
            // 0x0140 (vfx) maps to 0x0280, and so on.
            var indicesByAddress = new Dictionary<int, List<int>>();

            for (int i = 0; i < nodeSet.NodeIDs.Length; i++)
            {
                ushort partialId = (ushort)(nodeSet.NodeIDs[i] & 0xFFFFu);
                int address = EncodePoseDestination(partialId);

                if (!indicesByAddress.TryGetValue(address, out List<int> indices))
                {
                    indices = new List<int>();
                    indicesByAddress.Add(address, indices);
                }

                indices.Add(i);
            }

            foreach (var entry in indicesByAddress.OrderBy(pair => pair.Key))
            {
                int address = entry.Key;
                List<int> indices = entry.Value;

                // More than one NodeSet entry has this candidate destination.
                // Do not guess which node the animation should control.
                if (indices.Count != 1)
                {
                    ambiguousAddressCount++;

                    diagnostics.AppendLine(
                        $"NODESET MAP: address=0x{address:X4}; " +
                        $"matchingNodeSetEntries={indices.Count}; skipped as ambiguous.");

                    continue;
                }

                int nodeSetIndex = indices[0];

                // Resolve the name using the NodeSet's associated NameSet
                // and the original NodeSet index.
                string nodeName = characterInfo.NamePool.GetString(
                    nodeSet.NameSet, nodeSetIndex);

                if (string.IsNullOrWhiteSpace(nodeName))
                {
                    unresolvedNameCount++;

                    diagnostics.AppendLine(
                        $"NODESET MAP: address=0x{address:X4}; " +
                        $"nodeSetIndex={nodeSetIndex}; unresolved name.");

                    continue;
                }

                // The resolved name must identify exactly one exported glTF node.
                if (!gltfNodesByName.TryGetValue(nodeName, out List<Node> matchingNodes))
                {
                    missingGltfNodeCount++;

                    diagnostics.AppendLine(
                        $"NODESET MAP: address=0x{address:X4}; " +
                        $"name=\"{nodeName}\"; no matching glTF node.");

                    continue;
                }

                if (matchingNodes.Count != 1)
                {
                    ambiguousGltfNameCount++;

                    diagnostics.AppendLine(
                        $"NODESET MAP: address=0x{address:X4}; " +
                        $"name=\"{nodeName}\"; matchingGltfNodes={matchingNodes.Count}; skipped.");

                    continue;
                }

                Node node = matchingNodes[0];

                // root.move may be an animation-only NodeSet entry rather than a
                // serialized CharacterInfo.Bones record. CMDLExporter creates its
                // synthetic glTF node only when this name is present in AnimContext.
                // Give that node an identity bind transform so its CompStream values
                // animate the character root and naturally propagate to the rig below.
                if (!bonesByName.TryGetValue(nodeName, out List<CHPR.BoneData> matchingBones) ||
                    matchingBones.Count != 1)
                {
                    if (string.Equals(nodeName, "root.move", StringComparison.Ordinal))
                    {
                        tracksByAddress.Add(
                            address,
                            new List<BoneTrack>
                            {
                                new BoneTrack
                                {
                                    Bone = null,
                                    Node = node,
                                    BindTranslation = Vector3.Zero,
                                    BindRotation = Quaternion.Identity,
                                    BindScale = Vector3.One
                                }
                            });

                        nodeMatches++;
                        diagnostics.AppendLine(
                            $"NODESET MAP: address=0x{address:X4}; name=\"root.move\"; " +
                            "using identity bind for the synthetic animation root.");
                        continue;
                    }

                    missingBoneDataCount++;

                    diagnostics.AppendLine(
                        $"NODESET MAP: address=0x{address:X4}; " +
                        $"name=\"{nodeName}\"; " +
                        $"matchingBoneRecords={matchingBones?.Count ?? 0}; skipped.");

                    continue;
                }

                CHPR.BoneData bone = matchingBones[0];

                if (!Matrix4x4.Decompose(
                        bone.LocalTransform,
                        out Vector3 bindScale,
                        out Quaternion bindRotation,
                        out Vector3 bindTranslation))
                {
                    bindScale = Vector3.One;
                    bindRotation = Quaternion.Identity;
                    bindTranslation = Vector3.Zero;
                }

                diagnostics.AppendLine(
                    $"NODESET BIND SCALE: destination=0x{address:X4}; " +
                    $"name=\"{nodeName}\"; " +
                    $"bindScale=[{bindScale.X.ToString("G9", CultureInfo.InvariantCulture)}, " +
                    $"{bindScale.Y.ToString("G9", CultureInfo.InvariantCulture)}, " +
                    $"{bindScale.Z.ToString("G9", CultureInfo.InvariantCulture)}]; " +
                    "animated scale will be composed multiplicatively.");

                // Keep the existing BoneTrack type and bind-pose representation.
                tracksByAddress.Add(
                    address,
                    new List<BoneTrack>
                    {
                new BoneTrack
                {
                    Bone = bone,
                    Node = node,
                    BindTranslation = bindTranslation,
                    BindRotation = SafeNormalize(
                        bindRotation, Quaternion.Identity),
                    BindScale = bindScale
                }
                    });

                nodeMatches++;
            }

            diagnostics.AppendLine(
                "NODESET DESTINATION ENCODING: partial ID uses 0x20-byte element units; " +
                "CompStream destination uses 0x40-byte element units (five-bit lane preserved).");
            diagnostics.AppendLine(
                "NODESET MAP SUMMARY: " +
                $"nodeSetEntries={nodeSet.NodeIDs.Length}; " +
                $"mappedDestinations={tracksByAddress.Count}; " +
                $"matchedNodes={nodeMatches}; " +
                $"unresolvedNames={unresolvedNameCount}; " +
                $"missingGltfNodes={missingGltfNodeCount}; " +
                $"missingBoneRecords={missingBoneDataCount}; " +
                $"ambiguousAddresses={ambiguousAddressCount}; " +
                $"ambiguousGltfNames={ambiguousGltfNameCount}.");

            if (CHPR.DiagnosticsEnabled)
            {
                Console.WriteLine(
                    "[CHPR] NodeSet map: " +
                    $"entries={nodeSet.NodeIDs.Length}, " +
                    $"mappedDestinations={tracksByAddress.Count}, " +
                    $"matchedNodes={nodeMatches}, " +
                    $"unresolvedNames={unresolvedNameCount}, " +
                    $"missingGltfNodes={missingGltfNodeCount}, " +
                    $"missingBoneRecords={missingBoneDataCount}, " +
                    $"ambiguousAddresses={ambiguousAddressCount}, " +
                    $"ambiguousGltfNames={ambiguousGltfNameCount}.");
            }

            return tracksByAddress;
        }

        private static void SaveDiagnosticsFile(string path, StringBuilder diagnostics)
        {
            if (!CHPR.DiagnosticsEnabled)
                return;

            try
            {
                string directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(directory))
                    Directory.CreateDirectory(directory);
                File.WriteAllText(path, diagnostics.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                Console.WriteLine($"[CHPR] Animation diagnostics saved: {Path.GetFullPath(path)}");
            }
            catch (Exception ex)
            {
                // Diagnostics must never turn an otherwise valid static or animated export into a failure.
                Console.WriteLine($"[CHPR] Could not write animation diagnostics file '{path}': {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static void AppendRawCompStreamDiagnostics(StringBuilder diagnostics, string rawDiagnosticsDirectory, int entryIndex, uint outputSlot, string gameName, CHPRCompStreamAnimation.ParsedClip clip)
        {
            if (!CHPR.DiagnosticsEnabled)
                return;

            byte[] data = clip.RawCompStream;
            diagnostics.AppendLine("  RAW COMPSTREAM DATA");
            if (data == null)
            {
                diagnostics.AppendLine("  RawCompStream is null; no binary dump was written.");
                return;
            }

            Directory.CreateDirectory(rawDiagnosticsDirectory);
            string safeName = SanitizeDiagnosticFileName(gameName);
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "unresolved";
            if (safeName.Length > 40) safeName = safeName.Substring(0, 40);
            string fileName = $"entry_{entryIndex:D4}_slot_{outputSlot:D4}_{safeName}.compstream.bin";
            string path = Path.Combine(rawDiagnosticsDirectory, fileName);
            File.WriteAllBytes(path, data);

            string sha256;
            using (SHA256 sha = SHA256.Create())
                sha256 = BitConverter.ToString(sha.ComputeHash(data)).Replace("-", string.Empty);

            diagnostics.AppendLine($"  RawCompStreamLength=0x{data.Length:X} ({data.Length} bytes); SHA256={sha256};");
            diagnostics.AppendLine($"  RawCompStreamBinary={path}");
            AppendHexWindow(diagnostics, data, "CompStream beginning", 0, MaxDiagnosticHexBytes);
            if (clip.HeaderSize >= 0 && clip.HeaderSize < data.Length)
                AppendHexWindow(diagnostics, data, "Header boundary", Math.Max(0, clip.HeaderSize - 32), 64);
            if (clip.DescriptorOffset >= 0 && clip.DescriptorOffset < data.Length)
                AppendHexWindow(diagnostics, data, "Descriptor area", Math.Max(0, clip.DescriptorOffset - 16), MaxDiagnosticHexBytes);
            if (clip.BitstreamOffset >= 0 && clip.BitstreamOffset < data.Length)
                AppendHexWindow(diagnostics, data, "Bitstream area", Math.Max(0, checked((int)clip.BitstreamOffset) - 16), MaxDiagnosticHexBytes);
            diagnostics.AppendLine();
        }

        private static void AppendHexWindow(StringBuilder diagnostics, byte[] data, string label, int offset, int requestedLength)
        {
            if (data == null || offset < 0 || offset >= data.Length || requestedLength <= 0)
                return;
            int length = Math.Min(requestedLength, data.Length - offset);
            diagnostics.AppendLine($"  HEX {label}: offset=0x{offset:X}; length=0x{length:X} ({length} bytes).");
            int end = offset + length;
            for (int line = offset; line < end; line += 16)
            {
                int count = Math.Min(16, end - line);
                var hex = new StringBuilder(count * 3);
                var ascii = new StringBuilder(count);
                for (int i = 0; i < count; i++)
                {
                    byte value = data[line + i];
                    if (i > 0) hex.Append(' ');
                    hex.Append(value.ToString("X2"));
                    ascii.Append(value >= 0x20 && value <= 0x7E ? (char)value : '.');
                }
                diagnostics.AppendLine($"    {line:X8}: {hex.ToString().PadRight(47)} |{ascii}|");
            }
        }

        private static void AppendSamplingBytecodeListings(StringBuilder diagnostics, CHPRCompStreamAnimation.ParsedClip clip)
        {
            if (!CHPR.DiagnosticsEnabled)
                return;

            byte[] data = clip.RawCompStream;
            if (data == null) return;
            diagnostics.AppendLine("  SAMPLING BYTECODE INSTRUCTION LISTINGS (diagnostic-only)");
            foreach (CHPRCompStreamAnimation.StreamInfo stream in clip.Streams.OrderBy(s => s.Index))
            {
                int start = stream.SamplingBytecodeOffset;
                diagnostics.AppendLine($"  Stream {stream.Index}: bytecode listing begins at 0x{start:X}.");
                try
                {
                    AppendSamplingBytecodeRangeListing(diagnostics, data, start, data.Length, stream.Index, 0);
                }
                catch (Exception ex)
                {
                    diagnostics.AppendLine($"    Listing stopped safely: {ex.GetType().Name}: {ex.Message}");
                }
            }
            diagnostics.AppendLine();
        }

        private static void AppendSamplingBytecodeRangeListing(StringBuilder diagnostics, byte[] data, int start, int end, int streamIndex, int depth)
        {
            const int MaxNestedBlocks = 16;
            if (depth > MaxNestedBlocks)
                throw new InvalidDataException("Nested sampling bytecode exceeded diagnostic depth limit.");
            if (start < 0 || end < start || end > data.Length || start >= end)
                throw new InvalidDataException($"Invalid sampling bytecode range 0x{start:X}-0x{end:X}.");

            int q = start;
            int logged = 0;
            while (q < end && logged < MaxDiagnosticOpcodeLinesPerStream)
            {
                int op = data[q];
                if (op == 0)
                {
                    diagnostics.AppendLine($"    stream={streamIndex} depth={depth} offset=0x{q:X} opcode=0 END raw=[{FormatHexBytes(data, q, 1)}]");
                    return;
                }
                if (op == 1)
                {
                    if (q > end - 3) throw new InvalidDataException($"Truncated opcode-1 header at 0x{q:X}.");
                    int payloadLength = ReadDiagnosticUInt16(data, q + 1);
                    int bodyStart = q + 3;
                    int bodyEnd = checked(bodyStart + payloadLength);
                    if (bodyEnd > end) throw new InvalidDataException($"Opcode-1 block at 0x{q:X} exceeds containing range.");
                    diagnostics.AppendLine($"    stream={streamIndex} depth={depth} offset=0x{q:X} opcode=1 NESTED length={payloadLength} raw=[{FormatHexBytes(data, q, Math.Min(3 + payloadLength, MaxDiagnosticHexBytes))}]{(3 + payloadLength > MaxDiagnosticHexBytes ? " ..." : string.Empty)}");
                    AppendSamplingBytecodeRangeListing(diagnostics, data, bodyStart, bodyEnd, streamIndex, depth + 1);
                    return;
                }
                if (op == 4)
                {
                    if (q > end - 3) throw new InvalidDataException($"Truncated opcode-4 header at 0x{q:X}.");
                    int count = data[q + 1];
                    int bitfieldLength = checked(3 + count * 2);
                    RequireDiagnosticBytecodeRange(data, q, bitfieldLength, end, "opcode-4 block", q);
                    diagnostics.AppendLine($"    stream={streamIndex} depth={depth} offset=0x{q:X} opcode=4 BITFIELD count={count} length={bitfieldLength} raw=[{FormatHexBytes(data, q, Math.Min(bitfieldLength, MaxDiagnosticHexBytes))}]{(bitfieldLength > MaxDiagnosticHexBytes ? " ..." : string.Empty)}");
                    q += bitfieldLength; logged++; continue;
                }
                if (op == 5)
                {
                    diagnostics.AppendLine($"    stream={streamIndex} depth={depth} offset=0x{q:X} opcode=5 EVENT raw=[{FormatHexBytes(data, q, 1)}]");
                    q++; logged++; continue;
                }
                if (q > end - 4) throw new InvalidDataException($"Truncated sampling-bytecode instruction at 0x{q:X}.");
                int entryCount = data[q + 1];
                int destination = ReadDiagnosticUInt16(data, q + 2);
                int entrySize;
                string kind;
                switch (op)
                {
                    case 2: entrySize = 6; kind = "TRANSFORM"; break;
                    case 3: entrySize = 4; kind = "ROTATION_TRANSLATION"; break;
                    case 6: entrySize = 2; kind = "SCALAR"; break;
                    case 7: entrySize = 2; kind = "INTEGER"; break;
                    default:
                        diagnostics.AppendLine($"    stream={streamIndex} depth={depth} offset=0x{q:X} opcode={op} UNKNOWN_TERMINATES raw=[{FormatHexBytes(data, q, Math.Min(end - q, 16))}]");
                        return;
                }
                int length = checked(4 + entryCount * entrySize);
                RequireDiagnosticBytecodeRange(data, q, length, end, kind + " instruction", q);
                diagnostics.AppendLine($"    stream={streamIndex} depth={depth} offset=0x{q:X} opcode={op} kind={kind} count={entryCount} length={length} " +
                    $"destination=0x{destination:X4} slot={destination & 0x3F} element={(destination >> 6) & 0x3FF} " +
                    $"raw=[{FormatHexBytes(data, q, Math.Min(length, MaxDiagnosticHexBytes))}]{(length > MaxDiagnosticHexBytes ? " ..." : string.Empty)}");
                q += length; logged++;
            }
            if (q < end)
                diagnostics.AppendLine($"    stream={streamIndex} depth={depth}: listing capped after {MaxDiagnosticOpcodeLinesPerStream} instructions in this range.");
        }

        private static string FormatHexBytes(byte[] data, int offset, int count)
        {
            if (data == null || offset < 0 || count <= 0 || offset >= data.Length) return string.Empty;
            int length = Math.Min(count, data.Length - offset);
            return BitConverter.ToString(data, offset, length).Replace("-", " ");
        }

        private static void TryAppendSampledOutputValueDiagnostics(StringBuilder diagnostics, float clipFrameTime, CHPRCompStreamAnimation.Pose pose)
        {
            if (!CHPR.DiagnosticsEnabled)
                return;
            try
            {
                AppendSampledOutputValueDiagnostics(diagnostics, clipFrameTime, pose);
            }
            catch (Exception ex)
            {
                diagnostics.AppendLine($"  Sampled-output snapshot failed at clipFrame={clipFrameTime:G9} without affecting export: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static void AppendSampledOutputValueDiagnostics(StringBuilder diagnostics, float clipFrameTime, CHPRCompStreamAnimation.Pose pose)
        {
            if (pose == null || pose.Transforms == null)
            {
                diagnostics.AppendLine($"  SAMPLED OUTPUT SNAPSHOT clipFrame={clipFrameTime:G9}: Pose or Transform dictionary is null.");
                return;
            }
            List<KeyValuePair<int, float[]>> entries = pose.Transforms.OrderBy(pair => pair.Key).ToList();
            diagnostics.AppendLine($"  SAMPLED OUTPUT SNAPSHOT clipFrame={clipFrameTime:G9}; transformEntryCount={entries.Count}; " +
                $"note=decoded Pose.Transforms values, not raw internal buffer bytes.");
            int count = Math.Min(entries.Count, MaxDiagnosticPoseEntries);
            for (int i = 0; i < count; i++)
            {
                KeyValuePair<int, float[]> pair = entries[i];
                string values = pair.Value == null ? "<null>" : string.Join(", ", pair.Value.Select(value =>
                    value.ToString("G9", System.Globalization.CultureInfo.InvariantCulture)));
                diagnostics.AppendLine($"    destination=0x{pair.Key:X4} slot={pair.Key & 0x3F} element={(pair.Key >> 6) & 0x3FF} valueCount={(pair.Value == null ? 0 : pair.Value.Length)} values=[{values}]");
            }
            if (entries.Count > count)
                diagnostics.AppendLine($"    ... {entries.Count - count} additional destinations omitted by diagnostic output cap.");
        }

        private static void AppendBoneAddressDiagnostics(StringBuilder diagnostics, IReadOnlyList<CHPR.BoneData> allBones, IReadOnlyList<CHPR.BoneData> bonesWithAddresses, IReadOnlyDictionary<string, Node> nodesByName, IReadOnlyDictionary<int, List<BoneTrack>> tracksByAddress, int matchedNodeCount)
        {
            diagnostics.AppendLine("BONE ADDRESS MAP");
            diagnostics.AppendLine($"  skeletonBones={allBones.Count}; bonesWithPoseAddress={bonesWithAddresses.Count}; " +
                $"matchedRigNodes={matchedNodeCount}; distinctFullAddressGroupsInRig={tracksByAddress.Count}; " +
                $"distinctFullPoseAddresses={bonesWithAddresses.Select(b => b.PoseAddress).Distinct().Count()}.");
            diagnostics.AppendLine("  Address format: full=PoseAddress & 0x03FFFFFF; lower16=full & 0xFFFF; contextBits=(full >> 21) & 7.");

            foreach (CHPR.BoneData bone in bonesWithAddresses
                .OrderBy(b => b.PoseAddress)
                .ThenBy(b => b.Name, StringComparer.Ordinal))
            {
                int fullAddress = bone.PoseAddress & 0x03FFFFFF;
                int lower16 = fullAddress & 0xFFFF;
                int contextBits = (fullAddress >> 21) & 7;
                bool rigNodeMatched = !string.IsNullOrWhiteSpace(bone.Name) && nodesByName.ContainsKey(bone.Name);
                diagnostics.AppendLine($"  Bone name=\"{bone.Name ?? "(unnamed)"}\"; full=0x{fullAddress:X7}; " +
                    $"lower16=0x{lower16:X4}; contextBits={contextBits}; recordType={bone.PoseAddressRecordType}; " +
                    $"rigNodeMatched={rigNodeMatched}; fullAddressGroupContainsRigNode={tracksByAddress.ContainsKey(bone.PoseAddress)}.");
            }

            diagnostics.AppendLine("  DUPLICATE LOWER-16-BIT ADDRESS GROUPS (diagnostic only)");
            var duplicateLower16Groups = bonesWithAddresses
                .GroupBy(b => (b.PoseAddress & 0x03FFFFFF) & 0xFFFF)
                .Where(g => g.Count() > 1)
                .OrderBy(g => g.Key)
                .ToList();
            diagnostics.AppendLine($"  duplicateGroups={duplicateLower16Groups.Count}.");
            foreach (var group in duplicateLower16Groups)
            {
                diagnostics.AppendLine($"  lower16=0x{group.Key:X4}; count={group.Count()}; members=" +
                    string.Join(" | ", group.OrderBy(b => b.PoseAddress).ThenBy(b => b.Name, StringComparer.Ordinal)
                        .Select(b => $"{b.Name ?? "(unnamed)"}@0x{(b.PoseAddress & 0x03FFFFFF):X7}/ctx{((b.PoseAddress & 0x03FFFFFF) >> 21) & 7}")) + ".");
            }
            diagnostics.AppendLine();
        }

        private static Dictionary<int, List<int>> AppendStreamDestinationDiagnostics(StringBuilder diagnostics, CHPRCompStreamAnimation.ParsedClip clip)
        {
            diagnostics.AppendLine("  STREAM SAMPLING-BYTECODE DESTINATIONS");
            var byStream = new Dictionary<int, List<int>>();
            foreach (CHPRCompStreamAnimation.StreamInfo stream in clip.Streams.OrderBy(s => s.Index))
            {
                try
                {
                    List<int> destinations = ReadTransformDestinationsFromBytecode(clip, stream);
                    byStream[stream.Index] = destinations;
                    diagnostics.AppendLine($"  Stream {stream.Index}: samplingBytecodeOffset=0x{stream.SamplingBytecodeOffset:X}; " +
                        $"bitstreamOffset=0x{stream.BitstreamOffset:X}; groups={stream.GroupCount}; channels={stream.ChannelCount}; " +
                        $"hasActiveMoves={stream.HasActiveMoves}; activeMoveCount={stream.ActiveMoves.Count}; flag={stream.Flag}; " +
                        $"width={stream.Width}; frameBits={stream.FrameBits}; changedCountBitWidth={stream.ChangedCountBitWidth}; " +
                        $"constantPoolIndex={stream.ConstantPoolIndex}; transformEntries={destinations.Count}; " +
                        $"distinctDestinations={destinations.Distinct().Count()}; destinations=[{FormatDestinationList(destinations)}].");
                    foreach (CHPRCompStreamAnimation.ActiveMoveRecord move in stream.ActiveMoves)
                    {
                        string rotation = move.Rotation == null ? "<absent>" : string.Join(", ", move.Rotation.Select(v =>
                            v.ToString("G9", System.Globalization.CultureInfo.InvariantCulture)));
                        string translation = move.Translation == null ? "<absent>" : string.Join(", ", move.Translation.Select(v =>
                            v.ToString("G9", System.Globalization.CultureInfo.InvariantCulture)));
                        diagnostics.AppendLine($"    ActiveMove id={move.Id}; flags=0x{move.Flags:X2}; " +
                            $"velocity={move.Velocity.ToString("G9", System.Globalization.CultureInfo.InvariantCulture)}; " +
                            $"rotation=[{rotation}]; translation=[{translation}].");
                    }
                }
                catch (Exception ex)
                {
                    diagnostics.AppendLine($"  Stream {stream.Index}: destination scan failed without affecting export: {ex.GetType().Name}: {ex.Message}");
                }
            }

            List<int> union = byStream.Values.SelectMany(values => values).Distinct().OrderBy(value => value).ToList();
            diagnostics.AppendLine($"  BytecodeTransformDestinationUnionCount={union.Count}; destinations=[{FormatDestinationList(union)}].");
            var crossStreamCollisions = byStream
                .SelectMany(pair => pair.Value.Distinct().Select(destination => new { StreamIndex = pair.Key, Destination = destination }))
                .GroupBy(item => item.Destination)
                .Where(group => group.Select(item => item.StreamIndex).Distinct().Count() > 1)
                .OrderBy(group => group.Key)
                .ToList();
            diagnostics.AppendLine($"  DestinationsWrittenByMultipleStreams={crossStreamCollisions.Count}.");
            foreach (var group in crossStreamCollisions)
            {
                diagnostics.AppendLine($"  CrossStreamDestinationCollision=0x{group.Key:X4}; " +
                    $"streams=[{string.Join(", ", group.Select(item => item.StreamIndex).Distinct().OrderBy(index => index))}].");
            }
            return byStream;
        }

        /// <summary>
        /// Mirrors the sampling-bytecode instruction stepping used by CHPRCompStreamPlayer, but only
        /// extracts transform destinations for diagnostics. It never changes playback or bone mapping.
        /// </summary>
        private static List<int> ReadTransformDestinationsFromBytecode(CHPRCompStreamAnimation.ParsedClip clip, CHPRCompStreamAnimation.StreamInfo stream)
        {
            byte[] data = clip.RawCompStream;
            int start = stream.SamplingBytecodeOffset;
            if (data == null || start < 0 || start >= data.Length)
                throw new InvalidDataException($"Sampling-bytecode offset 0x{start:X} is outside the CompStream.");

            var result = new List<int>();
            ScanSamplingBytecodeRange(data, start, data.Length, result, 0, stream.SamplingBytecodeOffset);
            return result;
        }

        /// <summary>
        /// Diagnostic-only bytecode scanner based on the native dispatcher table at
        /// PTR_LAB_71017b3a58. Opcode 1 contains a ushort byte length followed by a
        /// nested instruction stream. The native handler evaluates that nested stream
        /// and stops this dispatch pass; it is not a fixed three-byte preamble.
        /// </summary>
        private static void ScanSamplingBytecodeRange(byte[] data, int start, int end, List<int> result, int depth, int streamOffset)
        {
            const int MaxInstructions = 100000;
            const int MaxNestedBlocks = 16;
            if (depth > MaxNestedBlocks)
                throw new InvalidDataException($"Sampling bytecode at 0x{streamOffset:X} exceeded {MaxNestedBlocks} nested opcode-1 blocks.");

            int q = start;
            for (int instructionIndex = 0; instructionIndex < MaxInstructions && q < end; instructionIndex++)
            {
                int op = data[q];
                if (op == 0)
                    return;

                // Native FUN_71000615d0 reads a uint16 length at q+1, executes the
                // nested opcode stream at q+3, then returns null on a cache miss.
                // This diagnostic pass always evaluates the nested block, as the
                // frame-zero sampler does for a freshly created player.
                if (op == 1)
                {
                    if (q > end - 3)
                        throw new InvalidDataException($"Truncated opcode-1 header at 0x{q:X}.");
                    int payloadLength = ReadDiagnosticUInt16(data, q + 1);
                    int bodyStart = q + 3;
                    int bodyEnd = checked(bodyStart + payloadLength);
                    if (bodyEnd > end)
                        throw new InvalidDataException($"Opcode-1 block at 0x{q:X} extends beyond its containing bytecode range.");

                    ScanSamplingBytecodeRange(data, bodyStart, bodyEnd, result, depth + 1, streamOffset);
                    return;
                }

                if (op == 4)
                {
                    if (q > end - 3)
                        throw new InvalidDataException($"Truncated opcode-4 header at 0x{q:X}.");
                    int bitfieldCount = data[q + 1];
                    int bitfieldBytes = checked(bitfieldCount * 2);
                    RequireDiagnosticBytecodeRange(data, q + 3, bitfieldBytes, end, "bitfield sampling entries", q);
                    // FUN_7100e58e10 updates auxiliary output bitfields; it emits no skeletal transform.
                    q += 3 + bitfieldBytes;
                    continue;
                }
                if (op == 5)
                {
                    // FUN_710006edd0 updates auxiliary action/event structures and consumes no inline payload.
                    q += 1;
                    continue;
                }
                if (q > end - 4)
                    throw new InvalidDataException($"Truncated sampling-bytecode instruction at 0x{q:X}.");

                int count = data[q + 1];
                int destination = ReadDiagnosticUInt16(data, q + 2);
                switch (op)
                {
                    case 2:
                        {
                            int bytes = checked(count * 6);
                            RequireDiagnosticBytecodeRange(data, q + 4, bytes, end, "transform sampling entries", q);
                            for (int i = 0; i < count; i++)
                                result.Add(AdvanceDiagnosticDestination(destination, 5 * i));
                            q += 4 + bytes;
                            break;
                        }
                    case 3:
                        {
                            int bytes = checked(count * 4);
                            RequireDiagnosticBytecodeRange(data, q + 4, bytes, end, "rotation/translation sampling entries", q);
                            for (int i = 0; i < count; i++)
                                result.Add(AdvanceDiagnosticDestination(destination, 7 * i));
                            q += 4 + bytes;
                            break;
                        }
                    case 6:
                    case 7:
                        {
                            int bytes = checked(count * 2);
                            RequireDiagnosticBytecodeRange(data, q + 4, bytes, end, "scalar/integer sampling entries", q);
                            q += 4 + bytes;
                            break;
                        }
                    default:
                        // Unknown opcodes terminate native dispatch. Do not guess an advance.
                        return;
                }
            }

            if (q >= end)
                return;
            throw new InvalidDataException($"Sampling bytecode at 0x{streamOffset:X} exceeded {MaxInstructions} instructions without termination.");
        }

        // CHPRCompStreamAnimation.ReadUInt16 is intentionally private to its class.
        // The exporter diagnostics only need a little-endian read of this two-byte field.
        private static int ReadDiagnosticUInt16(byte[] data, int offset)
        {
            if (data == null || offset < 0 || offset > data.Length - 2)
                throw new InvalidDataException($"Cannot read a diagnostic uint16 at offset 0x{offset:X}.");

            return data[offset] | (data[offset + 1] << 8);
        }

        private static void RequireDiagnosticBytecodeRange(byte[] data, int offset, int count, int end, string context, int instructionOffset)
        {
            if (data == null || offset < 0 || count < 0 || end < 0 || end > data.Length || offset > end - count)
                throw new InvalidDataException($"Truncated {context} at sampling-bytecode offset 0x{instructionOffset:X} (range end 0x{end:X}).");
        }

        private static int AdvanceDiagnosticDestination(int destination, int units)
        {
            return (destination & 0x3F) | (((destination >> 6) + units) << 6);
        }

        private static string FormatDestinationList(IEnumerable<int> destinations)
        {
            return string.Join(", ", destinations.Select(destination =>
                $"0x{destination:X4}(slot={destination & 0x3F},element={destination >> 6})"));
        }

        private static void AppendSampledPoseDiagnostics(StringBuilder diagnostics, CHPRCompStreamAnimation.Pose firstPose, IReadOnlyDictionary<int, List<int>> bytecodeDestinationsByStream, IReadOnlyList<CHPR.BoneData> bonesWithAddresses)
        {
            List<int> sampledDestinations = firstPose.Transforms.Keys.OrderBy(value => value).ToList();
            List<int> bytecodeDestinations = bytecodeDestinationsByStream.Values
                .SelectMany(values => values).Distinct().OrderBy(value => value).ToList();
            List<int> exactMatches = sampledDestinations
                .Where(destination => bonesWithAddresses.Any(bone => bone.PoseAddress == destination))
                .ToList();
            List<int> lower16CandidateDestinations = sampledDestinations
                .Where(destination => bonesWithAddresses.Any(bone =>
                    ((bone.PoseAddress & 0x03FFFFFF) & 0xFFFF) == (destination & 0xFFFF)))
                .ToList();
            List<int> bytecodeOnly = bytecodeDestinations.Except(sampledDestinations).ToList();
            List<int> sampledOnly = sampledDestinations.Except(bytecodeDestinations).ToList();

            diagnostics.AppendLine("  SAMPLED FRAME-0 DESTINATIONS");
            diagnostics.AppendLine($"  frame0TransformKeys={sampledDestinations.Count}; bytecodeDestinationUnion={bytecodeDestinations.Count}; " +
                $"exactFullAddressMatches={exactMatches.Count}; destinationsWithLower16Candidates={lower16CandidateDestinations.Count}; " +
                $"bytecodeOnly={bytecodeOnly.Count}; sampledOnly={sampledOnly.Count}.");
            diagnostics.AppendLine($"  Frame0Destinations=[{FormatDestinationList(sampledDestinations)}].");
            if (bytecodeOnly.Count > 0)
                diagnostics.AppendLine($"  BytecodeOnlyDestinations=[{FormatDestinationList(bytecodeOnly)}].");
            if (sampledOnly.Count > 0)
                diagnostics.AppendLine($"  SampledOnlyDestinations=[{FormatDestinationList(sampledOnly)}].");

            diagnostics.AppendLine("  DESTINATIONS WITH EXACT OR LOWER-16-BIT BONE CANDIDATES (lower-16 comparison is diagnostic only)");
            foreach (int destination in sampledDestinations)
            {
                List<CHPR.BoneData> exactBones = bonesWithAddresses
                    .Where(bone => bone.PoseAddress == destination)
                    .OrderBy(bone => bone.Name, StringComparer.Ordinal)
                    .ToList();
                List<CHPR.BoneData> lower16Candidates = bonesWithAddresses
                    .Where(bone => ((bone.PoseAddress & 0x03FFFFFF) & 0xFFFF) == (destination & 0xFFFF))
                    .OrderBy(bone => bone.PoseAddress)
                    .ThenBy(bone => bone.Name, StringComparer.Ordinal)
                    .ToList();
                if (exactBones.Count == 0 && lower16Candidates.Count == 0)
                    continue;

                diagnostics.AppendLine($"  destination=0x{destination:X4}; slot={destination & 0x3F}; element={destination >> 6}; " +
                    $"exactFullAddressBones=[{string.Join(", ", exactBones.Select(bone => bone.Name ?? "(unnamed)"))}]; " +
                    $"lower16Candidates=[{string.Join(" | ", lower16Candidates.Select(bone =>
                        $"{bone.Name ?? "(unnamed)"}@0x{(bone.PoseAddress & 0x03FFFFFF):X7}/ctx{((bone.PoseAddress & 0x03FFFFFF) >> 21) & 7}"))}].");
            }
            diagnostics.AppendLine("  Existing exact-full-address matching logic was not changed by this diagnostic pass.");
        }

        private static void EnsureTerminalHoldKey(List<float> keyframes, float terminalFrame)
        {
            if (keyframes == null)
                throw new ArgumentNullException(nameof(keyframes));

            if (keyframes.Count == 0)
                keyframes.Add(0);

            if (terminalFrame > keyframes[keyframes.Count - 1])
                keyframes.Add(terminalFrame);
        }

        private static string BuildAnimationName(CHPR.AnimationArrayEntry entry, int entryIndex)
        {
            // Keep the real game clip name intact. glTF permits full names; do not
            // truncate or sanitize the authored string when exporting the animation.
            string gameName = entry.GameAnimationName;
            if (string.IsNullOrWhiteSpace(gameName))
                gameName = $"entry{entryIndex:D3}";

            return entry.OutputSlot.ToString("D3") + "_" + gameName;
        }

        private static string SanitizeDiagnosticFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return string.Empty;

            var chars = new char[name.Length];
            int length = 0;
            bool previousUnderscore = false;

            foreach (char c in name)
            {
                bool safe = (c >= 'A' && c <= 'Z') ||
                    (c >= 'a' && c <= 'z') ||
                    (c >= '0' && c <= '9') ||
                    c == '_' || c == '-' || c == '.';

                char output = safe ? c : '_';
                if (output == '_' && previousUnderscore)
                    continue;

                chars[length++] = output;
                previousUnderscore = output == '_';
            }

            return new string(chars, 0, length).Trim('_', '-', '.');
        }

        private static void ApplySample(BoneTrack track, float[] sample, out Vector3 translation, out Quaternion rotation, out Vector3 scale)
        {
            translation = track.BindTranslation;
            rotation = track.BindRotation;
            scale = track.BindScale;

            if (sample == null)
                return;

            // CompStream output transform order is {qw,qx,qy,qz,scale xyz,translation xyz}
            // for opcode 2, or {qw,qx,qy,qz,translation xyz} for opcode 3.
            if (sample.Length >= 4 &&
                IsFinite(sample[0]) && IsFinite(sample[1]) && IsFinite(sample[2]) && IsFinite(sample[3]))
            {
                Quaternion clipRotation = new Quaternion(sample[1], sample[2], sample[3], sample[0]);
                clipRotation = SafeNormalize(clipRotation, Quaternion.Identity);
                rotation = SafeNormalize(Multiply(clipRotation, track.BindRotation), track.BindRotation);
            }

            int translationOffset = sample.Length == 10 ? 7 : 4;
            if (sample.Length >= translationOffset + 3 && !float.IsNaN(sample[translationOffset]))
            {
                // This matches Mocktroid's current pose application: animated translation
                // is an offset added to the local bind translation.
                translation += new Vector3(sample[translationOffset], sample[translationOffset + 1], sample[translationOffset + 2]);
            }

            if (sample.Length == 10 &&
                IsFinite(sample[4]) && IsFinite(sample[5]) && IsFinite(sample[6]))
            {
                // Native tween_scale_for_coords adds 1.0 to the decoded scale
                // channels. The relative-bone solver then copies those resulting
                // coordinate scale components directly; it does not multiply them
                // by the node's local bind scale.
                scale = new Vector3(sample[4], sample[5], sample[6]);
            }
        }

        private static Quaternion Multiply(Quaternion a, Quaternion b)
        {
            // Explicit Hamilton product to make the clip * bind ordering clear.
            return new Quaternion(
                a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
                a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
                a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
                a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);
        }

        private static Quaternion SafeNormalize(Quaternion value, Quaternion fallback)
        {
            float lengthSquared = value.LengthSquared();
            if (!IsFinite(lengthSquared) || lengthSquared < 1.0e-20f)
                return fallback;
            return Quaternion.Normalize(value);
        }

        private static bool HasAnyFiniteValue(float[] values)
        {
            foreach (float value in values)
                if (IsFinite(value))
                    return true;
            return false;
        }

        private static bool IsFinite(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        private static List<float[]> BuildConstantPools(CHPR.CharacterInfo characterInfo)
        {
            var pools = new List<float[]>();
            foreach (CHPR.SConstPool pool in characterInfo.ConstPools)
            {
                // Unknown1 is the index read from the SConstPool record and is the
                // index consumed by the stream table's constant-pool field.
                if (pool.Unknown1 > 0xFFF)
                    continue;

                while (pools.Count <= pool.Unknown1)
                    pools.Add(null);
                pools[pool.Unknown1] = pool.Unknowns2;
            }
            return pools;
        }

        private static void AppendTransformBindingCandidateDiagnostics(StringBuilder diagnostics, CHPR.CharacterInfo characterInfo, CHPRCompStreamAnimation.Pose pose)
        {
            diagnostics.AppendLine();
            diagnostics.AppendLine("TRANSFORM INDEX / SKELETON BINDING CANDIDATES (diagnostic-only)");

            if (characterInfo == null)
            {
                diagnostics.AppendLine("CharacterInfo is null.");
                return;
            }

            diagnostics.AppendLine($"NumModels={characterInfo.NumModels}; ModelNodes={characterInfo.ModelNodes?.Count ?? 0}; " +
                $"RenderContexts={characterInfo.RenderContexts?.Count ?? 0}; SkinnedBones={characterInfo.SkinnedBones?.Count ?? 0}.");

            AppendNodeSetSample(diagnostics, "AnimContext", characterInfo, characterInfo.AnimContext?.NodeSet);

            AppendNodeSetSample(diagnostics, "AbsContext", characterInfo, characterInfo.AbsContext?.NodeSet);

            if (characterInfo.AbsContext != null)
            {
                diagnostics.AppendLine($"AbsContext.Section5 entries={characterInfo.AbsContext.Section5?.Length ?? 0}.");
            }

            // Opcode 2 outputs ten-float transforms. Identify them by their
            // decoded value shape rather than assuming a destination lane.
            // Each transform advances five 0x40-byte destination elements.
            var rows = new List<(int Address, int Element, int Index)>();

            if (pose?.Transforms != null)
            {
                rows = pose.Transforms
                    .Where(pair => pair.Value != null && pair.Value.Length == 10)
                    .Select(pair =>
                    {
                        int element = (pair.Key >> 6) & 0x3FF;

                        return (Address: pair.Key, Element: element, Index: element % 5 == 0 ? element / 5 : -1);
                    })
                    .OrderBy(row => row.Element)
                    .ToList();
            }

            bool denseIndices = rows.Count > 0;

            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].Index != i)
                {
                    denseIndices = false;
                    break;
                }
            }

            diagnostics.AppendLine($"Ten-float transform rows={rows.Count}; indicesAreDenseFromZero={denseIndices}.");

            var contexts = characterInfo.RenderContexts ?? new List<CHPR.SRenderContext>();

            for (int contextIndex = 0; contextIndex < contexts.Count; contextIndex++)
            {
                CHPR.SRenderContext context = contexts[contextIndex];

                if (context == null)
                {
                    diagnostics.AppendLine($"RenderContext[{contextIndex}] is null.");
                    continue;
                }

                ushort[] boneIDs = context.SkinnedMatrixBoneIDs ?? Array.Empty<ushort>();

                int inverseMatrixCount = context.SkinnedInverseMatrices?.Length ?? 0;

                bool countMatches = denseIndices && boneIDs.Length == rows.Count;

                diagnostics.AppendLine($"RenderContext[{contextIndex}]: SkinnedMatrixBoneIDs={boneIDs.Length}; SkinnedInverseMatrices={inverseMatrixCount}; transformRowCountMatches={countMatches}.");

                // Print all rows only when the count matches; otherwise keep the
                // diagnostic short and show a sample without implying alignment.
                int rowsToPrint = countMatches ? rows.Count : Math.Min(12, Math.Min(rows.Count, boneIDs.Length));

                for (int i = 0; i < rowsToPrint; i++)
                {
                    var row = rows[i];

                    int nodeIndex = characterInfo.AbsContext?.NodeSet ?.FindIndex(boneIDs[i]) ?? -1;

                    string nodeName = "(unresolved)";

                    if (nodeIndex >= 0 && characterInfo.AbsContext?.NodeSet != null && characterInfo.NamePool != null)
                    {
                        nodeName = characterInfo.NamePool.GetString(characterInfo.AbsContext.NodeSet.NameSet, nodeIndex);

                        if (string.IsNullOrEmpty(nodeName))
                            nodeName = "(empty name)";
                    }

                    diagnostics.AppendLine($"  outputRow={row.Index}; destination=0x{row.Address:X4}; " +
                        $"element={row.Element}; contextEntry={i}; boneID=0x{boneIDs[i]:X4}; " +
                        $"absNodeIndex={nodeIndex}; absNodeName=\"{nodeName}\".");
                }
            }

            diagnostics.AppendLine("NOTE: These comparisons are candidates only; no transform-to-bone mapping or animation behavior was changed.");
            diagnostics.AppendLine();
        }

        private static void AppendNodeSetSample(StringBuilder diagnostics, string label, CHPR.CharacterInfo characterInfo, CHPR.SNodeSet nodeSet)
        {
            if (nodeSet?.NodeIDs == null)
            {
                diagnostics.AppendLine($"{label}.NodeSet is unavailable.");
                return;
            }

            diagnostics.AppendLine($"{label}.NodeSet: count={nodeSet.NodeIDs.Length}; nameSet={nodeSet.NameSet}.");
            int sampleCount = Math.Min(12, nodeSet.NodeIDs.Length);
            for (int i = 0; i < sampleCount; i++)
            {
                string name = characterInfo.NamePool == null ? string.Empty : characterInfo.NamePool.GetString(nodeSet.NameSet, i);

                diagnostics.AppendLine($"  {label}[{i}]: nodeID=0x{nodeSet.NodeIDs[i]:X8}; low16=0x{(nodeSet.NodeIDs[i] & 0xFFFF):X4}; name=\"{name}\".");
            }
        }

        private static void AppendNodeSetOutputDiagnostics(StringBuilder diagnostics, CHPRCompStreamAnimation.Pose pose, IReadOnlyDictionary<int, List<int>> bytecodeDestinationsByStream, IReadOnlyDictionary<int, List<BoneTrack>> tracksByAddress)
        {
            List<int> sampledDestinations = pose.Transforms.Keys.OrderBy(address => address).ToList();

            List<int> bytecodeDestinations = bytecodeDestinationsByStream.Values.SelectMany(addresses => addresses).Distinct().OrderBy(address => address).ToList();

            List<int> mappedDestinations = sampledDestinations.Where(address => tracksByAddress.ContainsKey(address)).ToList();

            List<int> unmappedDestinations = sampledDestinations.Except(mappedDestinations).ToList();

            diagnostics.AppendLine();
            diagnostics.AppendLine("SAMPLED DESTINATIONS VS ANIM CONTEXT NODESET");

            diagnostics.AppendLine($"SampledTransformDestinations={sampledDestinations.Count}; BytecodeDestinationUnion={bytecodeDestinations.Count}; MappedNodeSetDestinations={mappedDestinations.Count}; UnmappedSampledDestinations={unmappedDestinations.Count}.");

            foreach (int address in sampledDestinations)
            {
                if (!tracksByAddress.TryGetValue(address, out List<BoneTrack> tracks))
                {
                    diagnostics.AppendLine($"  UNMAPPED destination=0x{address:X4}; " +
                        $"slot={address & 0x3F}; element={(address >> 6) & 0x3FF}.");

                    continue;
                }

                string names = string.Join(", ", tracks.Select(track => track.Node.Name));

                diagnostics.AppendLine($"  MATCHED destination=0x{address:X4}; slot={address & 0x3F}; element={(address >> 6) & 0x3FF}; nodes=[{names}].");
            }

            diagnostics.AppendLine();
        }
    }
}
