using AvaloniaToolbox.Core.IO;
using DKCTF;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection.Metadata.Ecma335;
using System.Xml.Linq;
using static RetroStudioPlugin.Files.FileData.CHPR.SBaseInfo;

namespace RetroStudioPlugin.Files.FileData
{
    public class CHPR : FileForm
    {
        public List<CharacterInfo> CharacterInfos = new List<CharacterInfo>();

        /// <summary>
        /// Controls optional CHPR animation diagnostic output. Normal animation
        /// parsing and export are not disabled by this setting.
        /// </summary>
        public static bool DiagnosticsEnabled { get; set; } = false;

        public List<AnimationArrayEntry> animations = new List<AnimationArrayEntry>();

        public class AnimationArrayEntry
        {
            public int CharacterInfoIndex;
            public int AnimationIndex;
            public CHPR.SBaseInfo.AnimType? AnimationType;
            public bool IsAdditive;
            public string UnsupportedReason;
            public uint OutputSlot;
            public uint Offset;
            public uint Size;
            public CAnim Animation;
            public CHPRCompStreamAnimation.ParsedClip CompStreamClip;
            public string CompStreamParseError;
            public string GameAnimationName;
            public int GameAnimationNameIndex = -1;
            public int BytesParsed;
            public byte[] TrailingData = Array.Empty<byte>();
            public string ParseError;
        }

        private CAssetHeader CAssetHeader;


        public CHPR(System.IO.Stream stream) : base(stream)
        {
        }

        public override void Read(FileReader reader)
        {
            ReadCharacterProject(reader);
        }

        private void ReadCharacterProject(FileReader reader)
        {
            // The RFRM descriptor has already been consumed by FileForm. DataSize
            // describes the bytes following that 0x20-byte descriptor; the resource
            // footer is outside this range.
            long bodyEnd = checked(reader.BaseStream.Position + (long)FileHeader.DataSize);
            if (bodyEnd < reader.Position || bodyEnd > reader.BaseStream.Length)
                throw new InvalidDataException($"Invalid CHPR RFRM body boundary 0x{bodyEnd:X}.");

            CAssetHeader = reader.ReadStruct<CAssetHeader>();
            byte count = reader.ReadByte();
            for (int i = 0; i < count; i++)
            {
                bool isLastCharacterInfo = i == count - 1;
                CharacterInfos.Add(new CharacterInfo(reader, bodyEnd, isLastCharacterInfo));
            }

            if (reader.Position > bodyEnd)
                throw new InvalidDataException("CHPR character data extends beyond the RFRM body.");

            BuildAnimationEntries();
        }

        private void BuildAnimationEntries()
        {
            animations.Clear();
            for (int characterIndex = 0; characterIndex < CharacterInfos.Count; characterIndex++)
            {
                CharacterInfo characterInfo = CharacterInfos[characterIndex];
                for (int animationIndex = 0; animationIndex < characterInfo.Anims.Count; animationIndex++)
                {
                    CAnim animation = characterInfo.Anims[animationIndex];
                    var entry = new AnimationArrayEntry
                    {
                        CharacterInfoIndex = characterIndex,
                        AnimationIndex = animationIndex,
                        AnimationType = animation.BaseInfo?.Type,
                        IsAdditive = animation.BaseInfo?.IsAdditive ?? false,
                        OutputSlot = (uint)(animation.BaseInfo != null ? animation.BaseInfo.Index : animationIndex),
                        Offset = (uint)animationIndex,
                        Animation = animation,
                        GameAnimationName = characterInfo.NamePool.GetString(animation.BaseInfo?.PooledName),
                        Size = animation.AnimCompStream != null ? animation.AnimCompStream.TotalSize : 0u
                    };

                    if (animation.BaseInfo?.Type == AnimType.CompStream && animation.AnimCompStream != null)
                    {
                        try
                        {
                            byte[] rawCompStream = animation.AnimCompStream.ToRawCompStream();
                            entry.CompStreamClip = CHPRCompStreamAnimation.ParseRemastered(rawCompStream);
                        }
                        catch (Exception ex)
                        {
                            entry.CompStreamParseError = $"{ex.GetType().Name}: {ex.Message}";
                            entry.UnsupportedReason = $"CompStream parse failed: {entry.CompStreamParseError}";
                            Console.WriteLine($"[CHPR] Animation {characterIndex}:{animationIndex} " +
                                $"(name=\"{entry.GameAnimationName}\", slot={entry.OutputSlot}) " +
                                $"CompStream parse failed: {entry.CompStreamParseError}");
                        }
                    }
                    else if (animation.BaseInfo?.Type == AnimType.CompStream)
                    {
                        entry.UnsupportedReason = "CompStream payload is missing.";
                    }
                    else if (animation.BaseInfo != null)
                    {
                        entry.UnsupportedReason = $"{animation.BaseInfo.Type} animation data is parsed but not exported to skeletal glTF.";
                    }
                    else
                    {
                        entry.UnsupportedReason = "Animation has no parsed base-info record.";
                    }

                    animations.Add(entry);
                }
            }
        }

        public class CharacterInfo
        {
            public NamePool NamePool;
            public SPoseInfo PoseInfo;
            public SAnimContext AnimContext;
            public SAbsContext AbsContext;
            public SRenderContext RenderContext;

            public byte ModelCount;
            public byte ChannelCount;
            public byte AnchorCount;
            public ushort AnimationCount;
            public ushort AnimationParameterCount;
            public short AnimationNameSet;

            public bool HasStreamFragDecodeData;
            public bool HasConstPool;
            public bool HasCollisionPrimData;

            public List<BoneData> Bones = new List<BoneData>();
            public List<string> SkinnedBones = new List<string>();
            public List<int> SkinnedBoneNodeIndices = new List<int>();
            public List<SRenderContext> RenderContexts = new List<SRenderContext>();

            public byte NumModels => ModelCount;

            public List<SChannel> Channels = new List<SChannel>();
            public List<SFragDecode> FragDecodes = new List<SFragDecode>();
            public List<SConstPool> ConstPools = new List<SConstPool>();
            public List<CAnim> Anims = new List<CAnim>();
            public List<SAnchorInfo> AnchorInfos = new List<SAnchorInfo>();
            public List<SModelNode> ModelNodes = new List<SModelNode>();
            public SSubCharData SubCharData;
            public SComplexDataSet ComplexDataSet;
            public SEnumDataSet EnumDataSet;

            public List<CObjectId> AnimationGuids = new List<CObjectId>();
            public List<uint> LegacyAnimationIds = new List<uint>();

            // The remaining native optional sections (collision/effects/actions/
            // transitions/events) are retained byte-for-byte until their variable
            // length subformats are implemented.
            public long OptionalTailOffset = -1;
            public byte[] OptionalTailData = Array.Empty<byte>();
            public long UnparsedParameterTailOffset = -1;
            public byte[] UnparsedParameterTail = Array.Empty<byte>();

            public CharacterInfo(FileReader reader, long bodyEnd, bool mayConsumeTrailingOptionalData)
            {
                NamePool = new NamePool(reader);
                PoseInfo = new SPoseInfo(reader);
                AnimContext = new SAnimContext(reader);
                AbsContext = new SAbsContext(reader);
                RenderContext = new SRenderContext(reader);
                if (RenderContext != null)
                    RenderContexts.Add(RenderContext);

                // SChannel::Load has its own leading count byte. The following
                // ChannelCount byte is a separate CCharInfo field.
                byte channelArrayCount = reader.ReadByte();
                for (int i = 0; i < channelArrayCount; i++)
                    Channels.Add(new SChannel(reader));

                ModelCount = reader.ReadByte();
                ChannelCount = reader.ReadByte();
                AnchorCount = reader.ReadByte();
                AnimationCount = reader.ReadUInt16();
                AnimationParameterCount = reader.ReadUInt16();

                HasStreamFragDecodeData = reader.ReadBoolean();
                if (HasStreamFragDecodeData)
                {
                    uint count = reader.ReadUInt32();
                    if (count > 0x10000)
                        throw new InvalidDataException($"Unreasonable CHPR fragment-decode count: {count}.");
                    for (int i = 0; i < count; i++)
                        FragDecodes.Add(new SFragDecode(reader));
                }

                HasConstPool = reader.ReadBoolean();
                if (HasConstPool)
                {
                    uint count = reader.ReadUInt32();
                    if (count > 0x10000)
                        throw new InvalidDataException($"Unreasonable CHPR constant-pool count: {count}.");
                    for (int i = 0; i < count; i++)
                        ConstPools.Add(new SConstPool(reader));
                }

                // Native CCharInfo stores this as a signed short name-set index.
                AnimationNameSet = reader.ReadInt16();

                for (int i = 0; i < AnimationCount; i++)
                    Anims.Add(new CAnim(reader));

                for (int i = 0; i < AnchorCount; i++)
                    AnchorInfos.Add(new SAnchorInfo(reader));

                for (int i = 0; i < ModelCount; i++)
                    ModelNodes.Add(new SModelNode(reader));

                SubCharData = new SSubCharData(reader);
                ComplexDataSet = new SComplexDataSet(reader);
                EnumDataSet = new SEnumDataSet(reader);

                // CPASDatabase is a variable-length native structure. Do not guess
                // its size: retain the entire unparsed suffix if this resource has
                // animation-parameter nodes. The sample supplied for this pass has
                // zero parameter nodes, so its following identifiers can be decoded.
                if (AnimationParameterCount != 0)
                {
                    if (!mayConsumeTrailingOptionalData)
                        throw new InvalidDataException("CHPR has parameter nodes before another CharacterInfo; PAS database sizing is not implemented yet.");

                    UnparsedParameterTailOffset = reader.Position;
                    OptionalTailData = ReadRemaining(reader, bodyEnd, "CHPR PAS/optional tail");
                    UnparsedParameterTail = OptionalTailData;
                    BuildSkeleton();
                    return;
                }

                for (int i = 0; i < AnimationCount; i++)
                    AnimationGuids.Add(IOFileExtension.ReadID(reader));

                for (int i = 0; i < AnimationCount; i++)
                    LegacyAnimationIds.Add(reader.ReadUInt32());

                HasCollisionPrimData = reader.ReadBoolean();
                OptionalTailOffset = reader.Position;

                if (OptionalTailOffset < bodyEnd)
                {
                    if (!mayConsumeTrailingOptionalData)
                        throw new InvalidDataException("CHPR has variable-length optional CCharInfo data before another CharacterInfo.");

                    OptionalTailData = ReadRemaining(reader, bodyEnd, "CHPR optional CCharInfo data");
                }

                BuildSkeleton();
            }

            private static byte[] ReadRemaining(FileReader reader, long bodyEnd, string context)
            {
                long length = bodyEnd - reader.Position;
                if (length < 0 || length > int.MaxValue)
                    throw new InvalidDataException($"{context} has an invalid length: {length} bytes.");
                byte[] result = reader.ReadBytes((int)length);
                if (result.Length != length)
                    throw new EndOfStreamException($"Unexpected end of stream while reading {context}.");
                return result;
            }

            private void BuildSkeleton()
            {
                Bones.Clear();
                SkinnedBones.Clear();
                SkinnedBoneNodeIndices.Clear();

                if (AbsContext?.NodeSet?.NodeIDs == null || RenderContext == null)
                    return;

                // LegacyIndices are the node IDs paired with LegacyAbsInv matrices.
                // They are not array indices into SAbsContext.NodeData.
                var legacyInverseByNodeId = new Dictionary<ushort, Matrix4x4>();
                int legacyCount = Math.Min(
                    RenderContext.LegacyIndices?.Length ?? 0,
                    RenderContext.LegacyAbsoluteInverseMatrices?.Length ?? 0);

                for (int i = 0; i < legacyCount; i++)
                    legacyInverseByNodeId[RenderContext.LegacyIndices[i]] =
                        RenderContext.LegacyAbsoluteInverseMatrices[i];

                var bonesByNodeIndex = new Dictionary<int, BoneData>();

                // Preserve legacy matrix order for compatibility with the existing
                // Remastered model exporter, but resolve parent records by the actual
                // absolute NodeSet index rather than by the matrix-array index.
                for (int i = 0; i < RenderContext.LegacyIndices.Length; i++)
                {
                    ushort nodeId = RenderContext.LegacyIndices[i];
                    int nodeIndex = AbsContext.NodeSet.FindIndex(nodeId);
                    if (nodeIndex < 0 || nodeIndex >= AbsContext.NodeData.Length ||
                        !legacyInverseByNodeId.TryGetValue(nodeId, out Matrix4x4 inverseBind))
                    {
                        Console.WriteLine($"[CHPR] WARNING: Legacy render matrix {i} references unresolved node 0x{nodeId:X4}.");
                        continue;
                    }

                    ushort parentId = AbsContext.NodeData[nodeIndex].ParentNodeId;
                    int parentIndex = parentId == ushort.MaxValue
                        ? -1
                        : AbsContext.NodeSet.FindIndex(parentId);

                    string name = NamePool.GetString(AbsContext.NodeSet.NameSet, nodeIndex);
                    string parentName = parentIndex >= 0
                        ? NamePool.GetString(AbsContext.NodeSet.NameSet, parentIndex)
                        : null;

                    bool hasWorld = Matrix4x4.Invert(
                        Matrix4x4.Transpose(inverseBind), out Matrix4x4 world);

                    var bone = new BoneData
                    {
                        NodeID = nodeId,
                        NodeIndex = nodeIndex,
                        ParentIndex = parentIndex,
                        Name = name,
                        Parent = parentName,
                        InverseTransform = inverseBind,
                        WorldTransform = hasWorld ? world : Matrix4x4.Identity,
                        LocalTransform = hasWorld ? world : Matrix4x4.Identity,
                        HasInverseBindMatrix = true,
                        HasWorldTransform = hasWorld
                    };

                    Bones.Add(bone);
                    bonesByNodeIndex[nodeIndex] = bone;
                }

                foreach (BoneData bone in Bones)
                {
                    if (bone.ParentIndex < 0 ||
                        !bonesByNodeIndex.TryGetValue(bone.ParentIndex, out BoneData parent) ||
                        !parent.HasWorldTransform ||
                        !bone.HasWorldTransform)
                        continue;

                    if (Matrix4x4.Invert(parent.WorldTransform, out Matrix4x4 inverseParent))
                        bone.LocalTransform = bone.WorldTransform * inverseParent;
                }

                // The modern SRenderContext::mNodes array is the skin palette in
                // vertex-weight order. Keep one name per entry so CMDL bone indices
                // continue to address the same palette slots.
                foreach (ushort nodeId in RenderContext.Nodes)
                {
                    int nodeIndex = AbsContext.NodeSet.FindIndex(nodeId);
                    string boneName = nodeIndex >= 0
                        ? NamePool.GetString(AbsContext.NodeSet.NameSet, nodeIndex)
                        : $"__unresolved_bone_{nodeId:X4}";

                    SkinnedBones.Add(boneName);
                    SkinnedBoneNodeIndices.Add(nodeIndex);
                }
            }
        }

        public class BoneData
        {
            public ushort NodeID;
            public int NodeIndex;
            public int ParentIndex = -1;
            public string Name;
            public string Parent;
            public Matrix4x4 InverseTransform = Matrix4x4.Identity;
            public Matrix4x4 LocalTransform = Matrix4x4.Identity;
            public Matrix4x4 WorldTransform = Matrix4x4.Identity;
            public bool HasInverseBindMatrix;
            public bool HasWorldTransform;

            // Retained as compatibility placeholders for legacy diagnostic code.
            // Remastered animation mapping uses AnimContext.NodeSet IDs directly.
            public int PoseAddress = -1;
            public string PoseAddressRecordType = "unresolved";
        }

        public class SPoseInfo
        {
            public byte Count;
            public bool HasMovement;
            public ushort[] Values;

            public SPoseInfo(FileReader reader)
            {
                Count = reader.ReadByte();
                HasMovement = reader.ReadBoolean();
                Values = new ushort[Count];
                for (int i = 0; i < Count; i++)
                    Values[i] = reader.ReadUInt16();
            }
        }

        public class SNodeSet
        {
            public uint[] NodeIDs;
            public ushort NameSet;

            public SNodeSet(FileReader reader)
            {
                ushort count = reader.ReadUInt16();
                NameSet = reader.ReadUInt16();
                NodeIDs = reader.ReadUInt32s(count);
            }

            // Most CCharInfo references store only the low 16-bit node ID.
            public int FindIndex(uint partialId)
            {
                for (int i = 0; i < NodeIDs.Length; i++)
                    if ((NodeIDs[i] & 0xFFFF) == (partialId & 0xFFFF))
                        return i;
                return -1;
            }

            public int FindExactIndex(uint nodeId)
            {
                for (int i = 0; i < NodeIDs.Length; i++)
                    if (NodeIDs[i] == nodeId)
                        return i;
                return -1;
            }

            public int GetBoneID(int index) => (int)((NodeIDs[index] >> 16) & 0xFFFF);
            public int GetBoneParentID(int index) => (int)(NodeIDs[index] & 0xFFFF);
        }

        public class SAnimContextRecord
        {
            public short DeclaredSize;
            public byte[] Data;

            public SAnimContextRecord(short declaredSize, byte[] data)
            {
                DeclaredSize = declaredSize;
                Data = data;
            }
        }

        public class SAnimContext
        {
            // Native CCharInfo::SAnimContext fields.
            public byte FragmentCount;
            public byte TrackCount;
            public ushort DataSize;
            public ushort TrackSize;
            public ushort FragmentSize;

            public byte[] FragmentDescriptors;
            public byte[] Data;
            public short[] TrackSizes;
            public byte[] TrackData;
            public short[] FragmentSizes;
            public byte[] FragmentData;
            public List<SAnimContextRecord> Tracks = new List<SAnimContextRecord>();
            public List<SAnimContextRecord> Fragments = new List<SAnimContextRecord>();
            public SNodeSet NodeSet;

            private const int NativePointerSize = 8;

            public SAnimContext(FileReader reader)
            {
                FragmentCount = reader.ReadByte();
                TrackCount = reader.ReadByte();
                DataSize = reader.ReadUInt16();
                TrackSize = reader.ReadUInt16();
                FragmentSize = reader.ReadUInt16();

                FragmentDescriptors = ReadExact(reader, checked(FragmentCount * 6), "SAnimContext fragments");
                Data = ReadExact(reader, DataSize, "SAnimContext data");

                TrackSizes = new short[TrackCount];
                for (int i = 0; i < TrackCount; i++)
                    TrackSizes[i] = reader.ReadInt16();

                int trackDataLength = GetEntryDataLength(TrackSize, TrackCount, "SAnimContext track");
                TrackData = ReadExact(reader, trackDataLength, "SAnimContext track data");
                Tracks = SplitEntries(TrackSizes, TrackData, "SAnimContext tracks");

                FragmentSizes = new short[FragmentCount];
                for (int i = 0; i < FragmentCount; i++)
                    FragmentSizes[i] = reader.ReadInt16();

                int fragmentDataLength = GetEntryDataLength(FragmentSize, FragmentCount, "SAnimContext fragment");
                FragmentData = ReadExact(reader, fragmentDataLength, "SAnimContext fragment data");
                Fragments = SplitEntries(FragmentSizes, FragmentData, "SAnimContext fragments");

                NodeSet = new SNodeSet(reader);
            }

            private static int GetEntryDataLength(ushort totalSize, int count, string context)
            {
                int length = totalSize - checked(count * NativePointerSize);
                if (length < 0)
                    throw new InvalidDataException($"{context} table size is smaller than its native pointer table.");
                return length;
            }

            private static List<SAnimContextRecord> SplitEntries(short[] sizes, byte[] bytes, string context)
            {
                var result = new List<SAnimContextRecord>(sizes.Length);
                int expected = 0;
                foreach (short size in sizes)
                {
                    if (size < 0)
                        throw new InvalidDataException($"{context} contains a negative entry size ({size}).");
                    expected = checked(expected + size + 8);
                }

                if (expected != bytes.Length)
                    throw new InvalidDataException($"{context} payload length mismatch: entries require {expected} bytes, found {bytes.Length}.");

                int offset = 0;
                foreach (short size in sizes)
                {
                    int length = checked(size + 8);
                    byte[] record = new byte[length];
                    Buffer.BlockCopy(bytes, offset, record, 0, length);
                    result.Add(new SAnimContextRecord(size, record));
                    offset += length;
                }

                return result;
            }

            private static byte[] ReadExact(FileReader reader, int count, string context)
            {
                if (count < 0)
                    throw new InvalidDataException($"{context} has a negative byte count.");
                byte[] bytes = reader.ReadBytes(count);
                if (bytes.Length != count)
                    throw new EndOfStreamException($"Unexpected end of stream while reading {context}.");
                return bytes;
            }
        }

        public class SAbsNodeData
        {
            public ushort ParentNodeId;
            public ushort Unknown;
        }

        public class SAbsContext
        {
            public byte FragmentCount;
            public ushort NodeCount;
            public ushort DataSize;
            public ushort ExtraSize;
            public ushort AuxSize;

            public byte[] FragmentDescriptors;
            public byte[] Data;
            public byte[] ExtraData;
            public byte[] AuxData;
            public SNodeSet NodeSet;
            public SAbsNodeData[] NodeData;
            public (ushort, ushort)[] Section5;
            public byte Index;

            public SAbsContext(FileReader reader)
            {
                FragmentCount = reader.ReadByte();
                NodeCount = reader.ReadUInt16();
                DataSize = reader.ReadUInt16();
                ExtraSize = reader.ReadUInt16();
                AuxSize = reader.ReadUInt16();

                FragmentDescriptors = ReadExact(reader, checked(FragmentCount * 6), "SAbsContext fragments");
                Data = ReadExact(reader, DataSize, "SAbsContext data");
                ExtraData = ReadExact(reader, ExtraSize, "SAbsContext extra data");
                AuxData = ReadExact(reader, AuxSize, "SAbsContext auxiliary data");

                NodeSet = new SNodeSet(reader);
                NodeData = new SAbsNodeData[NodeCount];
                Section5 = new (ushort, ushort)[NodeCount];

                for (int i = 0; i < NodeCount; i++)
                {
                    ushort parentId = reader.ReadUInt16();
                    ushort unknown = reader.ReadUInt16();
                    NodeData[i] = new SAbsNodeData
                    {
                        ParentNodeId = parentId,
                        Unknown = unknown
                    };
                    Section5[i] = (parentId, unknown);
                }

                Index = reader.ReadByte();

                if (NodeSet.NodeIDs.Length != NodeCount)
                    throw new InvalidDataException($"SAbsContext node count ({NodeCount}) does not match its NodeSet ({NodeSet.NodeIDs.Length}).");
            }

            private static byte[] ReadExact(FileReader reader, int count, string context)
            {
                byte[] bytes = reader.ReadBytes(count);
                if (bytes.Length != count)
                    throw new EndOfStreamException($"Unexpected end of stream while reading {context}.");
                return bytes;
            }
        }

        public class SRenderContext
        {
            // Native CCharInfo::SRenderContext layout.
            public ushort NodeCount;
            public ushort RemapCount;
            public ushort IndexCount;
            public ushort LegacyCount;
            public int DataSize;

            public ushort[] Nodes;
            public ushort[] Remap;
            public ushort[] Indices;
            public ushort[] LegacyIndices;
            public Matrix4x4[] Transforms;
            public Matrix4x4[] LegacyAbsoluteInverseMatrices;
            public byte[] Data;

            // Compatibility aliases for the original Remastered reader/exporter.
            public ushort[] SkinnedMatrixBoneIDs => Nodes;
            public ushort[] InverseMatrixBoneIds => LegacyIndices;
            public ushort[] section2 => Remap;
            public ushort[] section3 => Indices;
            public byte[] section4 => Data;
            public Matrix4x4[] SkinnedInverseMatrices => Transforms;
            public Matrix4x4[] InverseMatrices => LegacyAbsoluteInverseMatrices;

            public SRenderContext(FileReader reader)
            {
                NodeCount = reader.ReadUInt16();
                RemapCount = reader.ReadUInt16();
                IndexCount = reader.ReadUInt16();
                LegacyCount = reader.ReadUInt16();
                DataSize = reader.ReadInt32();

                if (DataSize < 0)
                    throw new InvalidDataException($"SRenderContext has a negative data size: {DataSize}.");

                Nodes = reader.ReadUInt16s(NodeCount);
                Remap = reader.ReadUInt16s(RemapCount);
                Indices = reader.ReadUInt16s(IndexCount);
                LegacyIndices = reader.ReadUInt16s(LegacyCount);

                // mTransforms has one extra entry used by native render/bounds code.
                Transforms = reader.ReadMatrix3x4s(NodeCount + 1);
                LegacyAbsoluteInverseMatrices = reader.ReadMatrix3x4s(LegacyCount);

                Data = reader.ReadBytes(DataSize);
                if (Data.Length != DataSize)
                    throw new EndOfStreamException("Unexpected end of stream while reading SRenderContext data.");
            }
        }

        public class SChannel
        {
            public CPooledName PooledName;
            public ushort Unk2;
            public byte Unk3;
            public byte Unk4;

            public CObjectId Guid;

            public SChannel(FileReader reader)
            {
                PooledName = new CPooledName(reader);
                Unk2 = reader.ReadUInt16();
                Unk3 = reader.ReadByte();
                Unk4 = reader.ReadByte();
                Guid = IOFileExtension.ReadID(reader);
            }
        }

        public class SFragDecode
        {
            public ushort Unknown1;
            public ushort[] Unknowns2;

            public SFragDecode(FileReader reader)
            {
                Unknown1 = reader.ReadUInt16();
                ushort count = reader.ReadUInt16();
                Unknowns2 = reader.ReadUInt16s(count);
            }
        }

        public class SConstPool
        {
            public ushort Unknown1;
            public uint[] RawValues;
            public float[] Unknowns2;

            public SConstPool(FileReader reader)
            {
                Unknown1 = reader.ReadUInt16();
                ushort count = reader.ReadUInt16();
                RawValues = reader.ReadUInt32s(count);
                Unknowns2 = new float[count];
                for (int i = 0; i < count; i++)
                    Unknowns2[i] = BitConverter.Int32BitsToSingle(unchecked((int)RawValues[i]));
            }
        }

        public class SBaseInfo
        {
            public AnimType Type;
            // Native CAnim::SBaseInfo::mFlags.
            public byte Unk1;
            public ushort Index;
            public short AnimationId;

            // Native CAnim::SBaseInfo flags, serialized as individual booleans.
            public byte Unk3;
            public bool IsAdditive;
            public byte Unk4;
            public bool HasFlag1;
            public byte Unk5;
            public bool Flag1;
            public byte Unk6;
            public bool HasFlag2;
            public byte Unk7;
            public bool Flag2;

            public CPooledName PooledName;

            public SBaseInfo(FileReader reader)
            {
                Type = (AnimType)reader.ReadByte();
                Unk1 = reader.ReadByte();
                Index = reader.ReadUInt16();
                AnimationId = unchecked((short)Index);

                // Native CAnim.cpp reads mAdditive, mHasFlag1, optional mFlag1,
                // mHasFlag2, and optional mFlag2 in this exact order.
                Unk3 = reader.ReadByte();
                IsAdditive = Unk3 != 0;
                Unk4 = reader.ReadByte();
                HasFlag1 = Unk4 != 0;
                if (HasFlag1)
                {
                    Unk5 = reader.ReadByte();
                    Flag1 = Unk5 != 0;
                }
                Unk6 = reader.ReadByte();
                HasFlag2 = Unk6 != 0;
                if (HasFlag2)
                {
                    Unk7 = reader.ReadByte();
                    Flag2 = Unk7 != 0;
                }

                PooledName = new CPooledName(reader);
            }

            public enum AnimType : byte
            {
                CompStream,
                Sequence,
                Grid,
            }
        }

        public class CAnimCompStream
        {
            public uint TotalSize;
            public ushort DataOffset;
            public ushort Unk3;
            public uint Unk4;
            public float FrameRate;
            // Compatibility alias; native CAnimCompStream calls this mFrameRate.
            public float Scale
            {
                get => FrameRate;
                set => FrameRate = value;
            }
            public ushort Unk6;
            public uint Unk7;
            public ushort Unk8;

            public byte[] HeaderExtension = Array.Empty<byte>();
            public byte[] Data;

            public CPooledName PooledName;

            public CAnimCompStream(FileReader reader)
            {
                long start = reader.Position;

                TotalSize = reader.ReadUInt32();
                DataOffset = reader.ReadUInt16();
                Unk3 = reader.ReadUInt16();
                Unk4 = reader.ReadUInt32();
                FrameRate = reader.ReadSingle();
                Unk6 = reader.ReadUInt16();
                Unk7 = reader.ReadUInt32();
                Unk8 = reader.ReadUInt16();

                const int ParsedHeaderSize = 24;
                if (TotalSize < ParsedHeaderSize || TotalSize > int.MaxValue)
                    throw new InvalidDataException($"Invalid Remastered CompStream size: {TotalSize}.");
                if (DataOffset < ParsedHeaderSize || DataOffset > TotalSize)
                    throw new InvalidDataException($"Invalid Remastered CompStream data offset: {DataOffset}.");

                int extensionSize = DataOffset - ParsedHeaderSize;
                int dataSize = checked((int)(TotalSize - DataOffset));

                HeaderExtension = reader.ReadBytes(extensionSize);
                if (HeaderExtension.Length != extensionSize)
                    throw new EndOfStreamException("Unexpected end of Remastered CompStream header extension.");

                Data = reader.ReadBytes(dataSize);
                if (Data.Length != dataSize)
                    throw new EndOfStreamException("Unexpected end of Remastered CompStream data.");

                if (reader.Position - start != TotalSize)
                    throw new InvalidDataException("Remastered CompStream did not consume its declared size.");
            }

            /// <summary>
            /// Reconstructs the complete serialized CompStream block, including
            /// its parsed 24-byte header and any extension bytes, for the shared
            /// CompStream decoder.
            /// </summary>
            public byte[] ToRawCompStream()
            {
                if (TotalSize > int.MaxValue)
                    throw new InvalidDataException($"Remastered CompStream is too large: {TotalSize} bytes.");

                using (var stream = new MemoryStream(checked((int)TotalSize)))
                using (var writer = new BinaryWriter(stream))
                {
                    writer.Write(TotalSize);
                    writer.Write(DataOffset);
                    writer.Write(Unk3);
                    writer.Write(Unk4);
                    writer.Write(FrameRate);
                    writer.Write(Unk6);
                    writer.Write(Unk7);
                    writer.Write(Unk8);
                    writer.Write(HeaderExtension ?? Array.Empty<byte>());
                    writer.Write(Data ?? Array.Empty<byte>());

                    if (stream.Length != TotalSize)
                        throw new InvalidDataException($"Reconstructed Remastered CompStream has {stream.Length} bytes; header declares {TotalSize}.");

                    return stream.ToArray();
                }
            }
        }


        public class CAnimSequence
        {
            public byte Unk1;
            public byte Unk2;

            public byte[] Data;

            public float Unk3;

            public CPooledName PooledName;

            public List<CAnimSequenceEntry> Entries = new List<CAnimSequenceEntry>();

            public CAnimSequence(FileReader reader)
            {
                var numEntries = reader.ReadUInt32();
                var dataSize = reader.ReadUInt32();
                Unk1 = reader.ReadByte();
                Unk2 = reader.ReadByte();

                for (int i = 0; i < numEntries; i++)
                {
                    Entries.Add(new CAnimSequenceEntry()
                    {
                        Unk1 = reader.ReadByte(),
                        Unk2 = reader.ReadByte(),
                        Unk3 = reader.ReadByte(),
                        Unk4 = reader.ReadUInt16(),
                        Unk5 = reader.ReadUInt32(),
                    });
                }

                Data = reader.ReadBytes((int)dataSize);
                Unk3 = reader.ReadSingle();
            }

            public class CAnimSequenceEntry
            {
                public byte Unk1;
                public byte Unk2;
                public byte Unk3;
                public ushort Unk4;
                public uint Unk5;
            }
        }


        public class CGridPointData
        {
            public byte PointCount;
            public byte Unk1;
            public byte Unk2;
            public byte Unk3;
            public byte Unk4;
            public byte[] Unk5;
            public byte[] Unk6;

            public CGridPointData(FileReader reader)
            {
                PointCount = reader.ReadByte();
                Unk1 = reader.ReadByte();
                Unk2 = reader.ReadByte();
                Unk3 = reader.ReadByte();
                Unk4 = reader.ReadByte();
                Unk5 = reader.ReadBytes((int)PointCount);
                Unk6 = reader.ReadBytes((int)(Unk1 == 0 ? PointCount * 4 : 4));
            }
        }

        public class CGridGeo2d
        {
            public CGridPointData GridPointData;

            public byte[] Unk3;
            public byte[] Unk4;

            public byte[] Unk5;
            public byte[] Unk6;
            public byte[] Unk7;

            public CGridGeo2d(FileReader reader)
            {
                GridPointData = new CGridPointData(reader);
                byte num1 = reader.ReadByte();
                byte num2 = reader.ReadByte();
                byte num3 = reader.ReadByte();

                Unk3 = reader.ReadBytes(8);
                Unk4 = reader.ReadBytes(8);

                Unk5 = reader.ReadBytes(num1 * 4);
                Unk6 = reader.ReadBytes(num2 * 8);
                Unk7 = reader.ReadBytes(num3 * 4);
            }
        }


        public class CGridGeo1d
        {
            public CGridPointData GridPointData;

            public float Unk3;
            public float Unk4;

            public byte[] Buffer;

            public CGridGeo1d(FileReader reader)
            {
                GridPointData = new CGridPointData(reader);
                Unk3 = reader.ReadSingle();
                Unk4 = reader.ReadSingle();
                Buffer = reader.ReadBytes(GridPointData.PointCount * 4);
            }
        }

        public class CAnimGrid
        {
            public CGridGeo1d Grid1;
            public CGridGeo2d Grid2;
            public byte Type;

            public uint[] BlendWeights;        // Child Animation Ids
            public uint[] ChildAnimationIds;        // Blend Weights

            public CAnimGrid(FileReader reader)
            {
                var numUnk3 = reader.ReadInt32();
                Type = reader.ReadByte();
                switch (Type)
                {
                    case 0: // None
                        break;
                    case 1:
                        Grid1 = new CGridGeo1d(reader);
                        break;
                    case 2:
                        Grid2 = new CGridGeo2d(reader);
                        break;
                }

                var numUnk2 = reader.ReadInt32();
                if (numUnk2 > 0)
                {
                    BlendWeights = reader.ReadUInt32s(numUnk2);
                }

                if (numUnk3 > 0)
                {
                    ChildAnimationIds = reader.ReadUInt32s(numUnk3);
                }
            }
        }

        public class CAnim
        {
            public SBaseInfo BaseInfo;
            public CAnimCompStream AnimCompStream;
            public CAnimSequence AnimSequence;
            public CAnimGrid AnimGrid;

            public CAnim(FileReader reader)
            {
                BaseInfo = new SBaseInfo(reader);
                switch (BaseInfo.Type)
                {
                    case AnimType.CompStream:
                        AnimCompStream = new CAnimCompStream(reader);
                        break;
                    case AnimType.Sequence:
                        AnimSequence = new CAnimSequence(reader);
                        break;
                    case AnimType.Grid:
                        AnimGrid = new CAnimGrid(reader);
                        break;
                }
            }
        }

        public class SAnchorInfo
        {
            public ushort Unk1;
            public ushort Unk2;
            public uint Unk3;
            public uint Unk4;

            public SAnchorInfo(FileReader reader)
            {
                Unk1 = reader.ReadUInt16();
                Unk2 = reader.ReadUInt16();
                Unk3 = reader.ReadUInt32();
                Unk4 = reader.ReadUInt32();
            }
        }

        public class SModelNode
        {
            public CPooledName Name;
            public uint Unk1;
            public uint Unk2;
            public CObjectId Guid;
            public CObjectId ModelFileGuid;

            public SModelNode(FileReader reader)
            {
                Name = new CPooledName(reader);
                Unk1 = reader.ReadUInt32();
                Unk2 = reader.ReadUInt32();
                Guid = IOFileExtension.ReadID(reader);
                ModelFileGuid = IOFileExtension.ReadID(reader);
            }
        }

        public class SSubChar
        {
            public CPooledName Name;
            public CObjectId Guid;
            public byte ComplexVariableCount;
            public byte[] Data;
            public byte[] ComplexVariables;
            public int SerializedSize;

            public SSubChar(FileReader reader, int size)
            {
                if (size < 0)
                    throw new InvalidDataException($"Invalid CHPR subcharacter size: {size}.");

                SerializedSize = size;
                Name = new CPooledName(reader);
                Guid = IOFileExtension.ReadID(reader);
                ComplexVariableCount = reader.ReadByte();

                int variableBytes = checked(ComplexVariableCount * 12);
                int dataBytes = size - variableBytes;
                if (dataBytes < 0)
                    throw new InvalidDataException("CHPR subcharacter variable table exceeds its declared size.");

                Data = reader.ReadBytes(dataBytes);
                if (Data.Length != dataBytes)
                    throw new EndOfStreamException("Unexpected end of stream in CHPR subcharacter data.");

                ComplexVariables = reader.ReadBytes(variableBytes);
                if (ComplexVariables.Length != variableBytes)
                    throw new EndOfStreamException("Unexpected end of stream in CHPR subcharacter variables.");
            }
        }

        public class SSubCharData
        {
            public int[] DataSizes;
            public short DefaultIndex;
            public List<SSubChar> SubChars = new List<SSubChar>();

            public SSubCharData(FileReader reader)
            {
                ushort count = reader.ReadUInt16();
                DataSizes = new int[count];
                for (int i = 0; i < count; i++)
                    DataSizes[i] = reader.ReadInt32();

                DefaultIndex = reader.ReadInt16();
                if (DefaultIndex < -1 || DefaultIndex >= count)
                    throw new InvalidDataException($"CHPR default subcharacter index {DefaultIndex} is outside the subcharacter table.");

                for (int i = 0; i < count; i++)
                    SubChars.Add(new SSubChar(reader, DataSizes[i]));
            }
        }

        public class SComplexDataSet
        {
            public short Count;
            public ushort DataSize;
            public List<(ushort Id, ushort Offset)> Entries = new List<(ushort, ushort)>();
            public byte[] Data;

            public SComplexDataSet(FileReader reader)
            {
                Count = reader.ReadInt16();
                DataSize = reader.ReadUInt16();
                if (Count < 0)
                    throw new InvalidDataException($"Negative CHPR complex-data entry count: {Count}.");

                for (int i = 0; i < Count; i++)
                    Entries.Add((reader.ReadUInt16(), reader.ReadUInt16()));

                Data = reader.ReadBytes(DataSize);
                if (Data.Length != DataSize)
                    throw new EndOfStreamException("Unexpected end of stream in CHPR complex data.");
            }
        }

        public class SEnumDataSet
        {
            public int Count;
            public int DataSize;
            public List<(uint Id, uint Offset)> Entries = new List<(uint, uint)>();
            public byte[] Data;

            public SEnumDataSet(FileReader reader)
            {
                Count = reader.ReadInt32();
                DataSize = reader.ReadInt32();
                if (Count < 0 || DataSize < 0)
                    throw new InvalidDataException($"Invalid CHPR enum-data dimensions: {Count} entries, {DataSize} bytes.");

                if (Count > 0x100000 || DataSize > 0x10000000)
                    throw new InvalidDataException("CHPR enum-data dimensions exceed safety limits.");

                for (int i = 0; i < Count; i++)
                    Entries.Add((reader.ReadUInt32(), reader.ReadUInt32()));

                Data = reader.ReadBytes(DataSize);
                if (Data.Length != DataSize)
                    throw new EndOfStreamException("Unexpected end of stream in CHPR enum data.");
            }
        }

        public class CPooledName
        {
            public bool HasName;
            public uint NameID;

            public CPooledName(FileReader reader)
            {
                HasName = reader.ReadByte() != 0;
                if (HasName)
                    NameID = reader.ReadUInt32();
            }
        }

        public class CTransform4f
        {
            public Matrix4x4 Transform;

            public CTransform4f(FileReader reader)
            {
                Transform = reader.ReadMatrix3x4();
            }
        }

        public class NamePool
        {
            public List<string> Strings = new List<string>();
            public List<HashList> HashLists = new List<HashList>();

            public uint[] StringGroupCounts;
            public uint[] NameHashCounts;
            public uint TotalStringCount;

            public NamePool(FileReader reader)
            {
                uint stringTableSize = reader.ReadUInt32();
                if (stringTableSize > int.MaxValue)
                    throw new InvalidDataException($"CHPR name string table is too large: {stringTableSize} bytes.");

                long stringTableEnd = checked(reader.Position + stringTableSize);
                while (reader.Position < stringTableEnd)
                {
                    string value = reader.ReadStringZeroTerminated();
                    if (reader.Position > stringTableEnd)
                        throw new InvalidDataException("CHPR name string extends beyond its declared string table.");
                    Strings.Add(value);
                }

                if (reader.Position != stringTableEnd)
                    throw new InvalidDataException("CHPR name string table was not consumed exactly.");

                ushort groupCount = reader.ReadUInt16();
                ushort hashCount = reader.ReadUInt16();
                StringGroupCounts = reader.ReadUInt32s(groupCount);
                NameHashCounts = reader.ReadUInt32s(hashCount);
                TotalStringCount = reader.ReadUInt32();

                for (int i = 0; i < hashCount; i++)
                    HashLists.Add(new HashList(reader));

                if (TotalStringCount != Strings.Count)
                    Console.WriteLine($"[CHPR] WARNING: NamePool declares {TotalStringCount} strings but contains {Strings.Count}.");
            }

            public string GetString(int set, int index)
            {
                if (set < 0 || set >= HashLists.Count ||
                    index < 0 || index >= HashLists[set].StringIDs.Length)
                    return string.Empty;

                uint stringIndex = HashLists[set].StringIDs[index];
                return stringIndex < Strings.Count ? Strings[(int)stringIndex] : string.Empty;
            }

            public string GetString(CPooledName name)
            {
                if (name == null || !name.HasName || name.NameID >= Strings.Count)
                    return string.Empty;
                return Strings[(int)name.NameID];
            }
        }

        public class HashList
        {
            public uint[] Hashes;
            public uint[] StringIDs;

            public HashList(FileReader reader)
            {
                uint count = reader.ReadUInt32();
                if (count > 0x100000)
                    throw new InvalidDataException($"Unreasonable CHPR name-hash count: {count}.");
                Hashes = reader.ReadUInt32s((int)count);
                StringIDs = reader.ReadUInt32s((int)count);
            }

            public void Write(FileWriter writer)
            {
                writer.Write(this.Hashes.Length);
                writer.Write(this.Hashes);
                writer.Write(this.StringIDs);
            }
        }
    }
}