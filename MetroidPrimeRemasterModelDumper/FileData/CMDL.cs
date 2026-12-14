using AvaloniaToolbox.Core.IO;
using EvilWithin2Tool;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using static AvaloniaToolbox.Core.ConsoleLogger;
#nullable disable

namespace DKCTF
{
    /// <summary>
    /// Represents a model file format for loading mesh and material data.
    /// </summary>
    public class CMDL : FileForm
    {
        public SModelHeader Header;

        /// <summary>
        /// The meshes of the model used to display the model.
        /// </summary>
        public List<CMesh> Meshes = new List<CMesh>();

        public List<ModelLOD> ParsedLODs = new List<ModelLOD>();

        /// <summary>
        /// The materials of the model for rendering the mesh.
        /// </summary>
        public List<CMaterial> Materials = new List<CMaterial>();

        /// <summary>
        /// The vertex buffer list to read the buffer attributes.
        /// </summary>
        public List<VertexBuffer> VertexBuffers = new List<VertexBuffer>();

        /// <summary>
        /// The index buffer list to read the index buffer data.
        /// </summary>
        List<CGraphicsIndexBufferToken> IndexBuffer = new List<CGraphicsIndexBufferToken>();

        public List<byte[]> VertexBytes = new List<byte[]>();
        public List<byte[]> IndexBytes = new List<byte[]>();

        /// <summary>
        /// Determines which variant of the file to parse. Switch reads strings and materials differently.
        /// </summary>
        bool IsSwitch => this.FileHeader.FormType == "SMDL" && this.FileHeader.VersionA >= 0x3A ||
                         this.FileHeader.FormType == "CMDL" && this.FileHeader.VersionA >= 0x35 ||
                         this.FileHeader.FormType == "WMDL" && this.FileHeader.VersionA >= 0x36;

        public bool IsR11 = true;

        public byte[] unk1;
        public byte[] unk2;
        public uint shortCount;
        public ushort[] shorts;
        public byte lodCount;
        public LODinfo[] lods;
        public uint hasLODRule;
        public LodRule[] LodRules;

        /// <summary>
        /// The meta data header for parsing gpu buffers and decompressing.
        /// </summary>
        public SMetaData Meta;

        public CMDL() { }

        public CMDL(System.IO.Stream stream) : base(stream)
        {
        }

        public override void ReadMetaData(FileReader reader, CFormDescriptor pakVersion)
        {
            Meta = new SMetaData();
            Meta.Unknown = reader.ReadUInt32();
            Meta.GPUOffset = reader.ReadUInt32();
            Meta.ReadBufferInfo = IOFileExtension.ReadList<SReadBufferInfo>(reader);
            Meta.VertexBuffers = IOFileExtension.ReadList<SBufferInfo>(reader);
            Meta.IndexBuffers = IOFileExtension.ReadList<SBufferInfo>(reader);
        }

        public override void WriteMetaData(FileWriter writer, CFormDescriptor pakVersion)
        {
            writer.Write(Meta.Unknown);
            writer.Write(Meta.GPUOffset);
            IOFileExtension.WriteList(writer, Meta.ReadBufferInfo);
            IOFileExtension.WriteList(writer, Meta.VertexBuffers);
            IOFileExtension.WriteList(writer, Meta.IndexBuffers);
        }

        public override void ReadChunk(FileReader reader, CChunkDescriptor chunk)
        {
            switch (chunk.ChunkType)
            {
                case "CMDL":
                    break;
                case "WMDL":
                    break;
                case "SMDL":
                    reader.ReadUInt32(); //unk
                    break;
                case "HEAD":
                    Header = reader.ReadStruct<SModelHeader>();
                    break;
                case "MTRL":
                    if (IsSwitch)
                        ReadMaterials(reader);
                    else
                        ReadMaterialsU(reader);
                    break;
                case "MESH":
                    ReadMesh(reader);
                    break;
                case "VBUF":
                    ReadVertexBuffer(reader);
                    break;
                case "IBUF":
                    ReadIndexBuffer(reader);
                    break;
                case "GPU ":

                    long startPos = reader.Position;
                    for (int i = 0; i < Meta.IndexBuffers.Count; i++)
                    {
                        var buffer = Meta.IndexBuffers[i];
                        //First buffer or specific buffer
                        var info = Meta.ReadBufferInfo[(int)buffer.ReadBufferIndex];
                        //Seek into the buffer region
                        reader.SeekBegin(info.Offset + buffer.Offset);

                        //Decompress
                        var data = IOFileExtension.DecompressedBuffer(reader, buffer.CompressedSize, buffer.DecompressedSize, IsSwitch);
                        //  if (buffer.DecompressedSize != data.Length)
                        //      throw new Exception();

                        IndexBytes.Add(data);

                        //All indices
                        var indices = BufferHelper.LoadIndexBuffer(data, this.IndexBuffer[i].IndexType, IsSwitch);

                        //Read
                        foreach (var mesh in Meshes)
                        {
                            if (mesh.Header.IndexBufferIndex == i)
                            {
                                //Select indices to use
                                mesh.Indices = indices.Skip((int)mesh.Header.IndexStart).Take((int)mesh.Header.IndexCount).ToArray();
                            }
                        }
                    }

                    //Prepare buffer list
                    List<byte[]> vertexData = new List<byte[]>();
                    for (int i = 0; i < Meta.VertexBuffers.Count; i++)
                    {
                        var buffer = Meta.VertexBuffers[i];
                        //First buffer or specific buffer
                        var info = Meta.ReadBufferInfo[(int)buffer.ReadBufferIndex];
                        //Seek into the buffer region
                        reader.SeekBegin(info.Offset + buffer.Offset);

                        //Decompress
                        var data = IOFileExtension.DecompressedBuffer(reader, buffer.CompressedSize, buffer.DecompressedSize, IsSwitch);
                        if (buffer.DecompressedSize != data.Length)
                            throw new Exception();

                        VertexBytes.Add(data);

                        vertexData.Add(data);

                        startPos += buffer.CompressedSize;
                    }

                    int bufferID = 0;

                    for (int j = 0; j < VertexBuffers.Count; j++)
                    {
                        var vertexInfo = VertexBuffers[j];

                        int bufferCount = vertexInfo.NumBuffers;

                        if (bufferCount <= 0)
                            throw new Exception(
                                $"VBUF group {j} contains an invalid buffer count: {bufferCount}");

                        if (bufferID + bufferCount > vertexData.Count)
                        {
                            throw new Exception(
                                $"VBUF group {j} references physical buffers " +
                                $"{bufferID}..{bufferID + bufferCount - 1}, " +
                                $"but only {vertexData.Count} vertex buffers exist.");
                        }

                        foreach (var component in vertexInfo.Components)
                        {
                            if (component.BufferID >= vertexInfo.NumBuffers)
                            {
                                throw new Exception(
                                    $"VBUF group {j} component {component.Type} " +
                                    $"references buffer {component.BufferID}, " +
                                    $"but the group only has {vertexInfo.NumBuffers} buffers.");
                            }
                        }

                        Console.WriteLine(
                            $"VBUF Group {j}: " +
                            $"vertices={vertexInfo.VertexCount}, " +
                            $"physicalBuffers={vertexInfo.NumBuffers}, " +
                            $"baseBuffer={bufferID}");

                        bool hasBakedLightingCoord =
                            vertexInfo.Components.Any(
                                c => c.Type == EVertexComponent.in_bakedLightingCoord);

                        Console.WriteLine(
                            $"  BakedLightingCoord component: {hasBakedLightingCoord}");

                        var vertices = BufferHelper.LoadVertexBuffer(
                            vertexData,
                            bufferID,
                            vertexInfo,
                            IsSwitch,
                            this.IsMPR);

                        foreach (var mesh in Meshes)
                        {
                            if (mesh.Header.VertexBufferIndex == j)
                                mesh.SetupVertices(vertices.ToList());
                        }

                        // IMPORTANT:
                        // The next VBUF group begins after this group's actual
                        // physical buffer count, not after a fixed number of buffers.
                        bufferID += bufferCount;
                    }
                    break;
            }
        }

        private void ReadMaterialsU(FileReader reader)
        {
            uint numMaterials = reader.ReadUInt32();
            for (int i = 0; i < numMaterials; i++)
            {
                CMaterial material = new CMaterial();
                Materials.Add(material);
                material.Name = reader.ReadStringZeroTerminated();
                material.ID = reader.ReadStruct<CObjectId>();
                material.Type = reader.ReadStruct<Magic>();
                material.Flags = reader.ReadUInt32();
                uint numData = reader.ReadUInt32();

                //Actual data type data
                for (int j = 0; j < numData; j++)
                {
                    var dtype = reader.ReadStruct<Magic>();
                    uint dformat = reader.ReadUInt32();

                    //Console.WriteLine($"dtype {dtype} {dformat}");

                    switch (dformat)
                    {
                        case 0: //Texture
                            CTexture texture = new CTexture();
                            CMaterialTextureTokenData tokenData = reader.ReadStruct<CMaterialTextureTokenData>();
                            texture.textureTokenData = tokenData;
                            texture.type = dtype;
                            material.Textures.Add(texture);
                            break;
                        case 1: //Color
                            //material.Colors.Add(reader.ReadStruct<Color4f>());
                            material.Colors.Add(dtype, reader.ReadStruct<Color4f>());
                            break;
                        case 2: //Scaler
                            //material.Scalars.Add(reader.ReadSingle());
                            material.Scalars.Add(dtype, reader.ReadSingle());
                            break;
                        case 3: //int
                            //material.Int.Add(reader.ReadInt32());
                            material.Int.Add(dtype, reader.ReadInt32());
                            break;
                        case 4: //CLayeredTextureData
                            {
                                reader.ReadUInt32();
                                reader.ReadSingles(4); //color
                                reader.ReadSingles(4); //color
                                reader.ReadSingles(4); //color
                                reader.ReadByte(); //Flags
                                var texture1 = reader.ReadStruct<CObjectId>();
                                if (!texture1.IsZero())
                                    reader.ReadStruct<STextureUsageInfo>();
                                var texture2 = reader.ReadStruct<CObjectId>();
                                if (!texture2.IsZero())
                                    reader.ReadStruct<STextureUsageInfo>();
                                var texture3 = reader.ReadStruct<CObjectId>();
                                if (!texture3.IsZero())
                                    reader.ReadStruct<STextureUsageInfo>();
                                
                            }
                            break;
                        case 5: //int4
                            //material.Int4.Add(reader.ReadInt32s(4));
                            material.Int4.Add(dtype, reader.ReadInt32s(4));
                            break;
                        default:
                            throw new Exception($"Unsupported material type {dformat}!");
                    }
                }
            }
        }

        private void ReadMaterials(FileReader reader)
        {
            if (this.IsMPR)
                reader.ReadUInt32();
            uint numMaterials = reader.ReadUInt32();
            for (int i = 0; i < numMaterials; i++)
            {
                CMaterial material = new CMaterial();
                Materials.Add(material);

                uint size = reader.ReadUInt32();
                material.Name = reader.ReadFixedString((int)size);
                material.ID = reader.ReadStruct<CObjectId>();
                if (this.IsMPR)
                {
                    reader.ReadBytes(24); //Shader guid and extras?
                    uint numTypes = reader.ReadByte();
                    reader.ReadBytes(3);

                    for (int j = 0; j < numTypes; j++)
                    {
                        material.Features.Add(reader.ReadStruct<Magic>());
                    }

                    uint numDataInts = reader.ReadUInt32();

                    //A list of data types with extra flags
                    for (int j = 0; j < numDataInts; j++)
                    {
                        var dtype = reader.ReadStruct<Magic>();
                        var dformat = reader.ReadStruct<Magic>();
                        reader.ReadUInt16();
                    }
                }
                else
                    reader.ReadBytes(8); //Type, Flags

                uint numData = reader.ReadUInt32();

                for (int j = 0; j < numData; j++)
                {
                    string dtype = reader.ReadStruct<Magic>();
                    string dformat = reader.ReadStruct<Magic>();

                    material.DataTypes.Add(new CMaterialDataType
                    {
                        ID = dtype,
                        Format = dformat
                    });
                }

                //Actual data type data
                for (int j = 0; j < numData; j++)
                {
                    var dtype = reader.ReadStruct<Magic>();
                    var dformat = reader.ReadStruct<Magic>();

                    //Console.WriteLine($"dtype {dtype} {dformat}");
                    switch (dformat)
                    {
                        case "TXTR": //Texture
                            CTexture texture = new CTexture();
                            CMaterialTextureTokenData tokenData = reader.ReadStruct<CMaterialTextureTokenData>();
                            texture.textureTokenData = tokenData;
                            texture.type = dtype;
                            material.Textures.Add(texture);
                            break;
                        case "COLR": //Color
                            //material.Colors.Add(reader.ReadStruct<Color4f>());
                            material.Colors.Add(dtype, reader.ReadStruct<Color4f>());
                            break;
                        case "SCLR": //Scaler
                            //material.Scalars.Add(reader.ReadSingle());
                            material.Scalars.Add(dtype, reader.ReadSingle());
                            break;
                        case "INT ": //int
                            //material.Int.Add(reader.ReadInt32());
                            material.Int.Add(dtype, reader.ReadInt32());
                            break;
                        case "INT4": //int4
                            //material.Int4.Add(reader.ReadInt32s(4));
                            material.Int4.Add(dtype, reader.ReadInt32s(4));
                            break;
                        case "CPLX": //CLayeredTextureData
                            {
                                reader.ReadUInt32();
                                reader.ReadSingles(4); //color
                                reader.ReadSingles(4); //color
                                reader.ReadSingles(4); //color
                                reader.ReadByte(); //Flags

                                var texture1 = reader.ReadStruct<CObjectId>();
                                if (!texture1.IsZero())
                                {
                                    CTexture tex1 = new CTexture();
                                    var info1 = reader.ReadStruct<STextureUsageInfo>();
                                    CMaterialTextureTokenData tokenData1 = new CMaterialTextureTokenData();
                                    tokenData1.FileID = texture1;
                                    tokenData1.UsageInfo = info1;
                                    tex1.textureTokenData = tokenData1;
                                    tex1.type = dtype;
                                    material.Textures.Add(tex1);
                                }

                                var texture2 = reader.ReadStruct<CObjectId>();
                                if (!texture2.IsZero())
                                {
                                    CTexture tex2 = new CTexture();
                                    var info2 = reader.ReadStruct<STextureUsageInfo>();
                                    CMaterialTextureTokenData tokenData2 = new CMaterialTextureTokenData();
                                    tokenData2.FileID = texture2;
                                    tokenData2.UsageInfo = info2;
                                    tex2.textureTokenData = tokenData2;
                                    tex2.type = dtype;
                                    material.Textures.Add(tex2);
                                }

                                var texture3 = reader.ReadStruct<CObjectId>();
                                if (!texture3.IsZero())
                                {
                                    CTexture tex3 = new CTexture();
                                    var info3 = reader.ReadStruct<STextureUsageInfo>();
                                    CMaterialTextureTokenData tokenData3 = new CMaterialTextureTokenData();
                                    tokenData3.FileID = texture3;
                                    tokenData3.UsageInfo = info3;
                                    tex3.textureTokenData = tokenData3;
                                    tex3.type = dtype;
                                    material.Textures.Add(tex3);
                                }
                            }
                            break;
                        case "MA4": //Matrix4x4
                            //material.Matrices.Add(reader.ReadSingles(16));
                            material.Matrices.Add(dtype, reader.ReadSingles(16));
                            break;
                        default:
                            throw new Exception($"Unsupported material type {dformat}!");
                    }
                }
            }
        }

        private void ReadMesh(FileReader reader)
        {
            uint numMeshes = reader.ReadUInt32();
            for (int i = 0; i < numMeshes; i++)
            {
                var mesh = new CRenderMesh();

                if (this.IsMPR)
                    mesh = reader.ReadStruct<CRenderMesh>();
                else if (IsR11)
                {
                    mesh.MaterialIndex = reader.ReadUInt16();
                    mesh.VertexBufferIndex = reader.ReadByte();
                    mesh.IndexBufferIndex = reader.ReadByte();
                    mesh.IndexStart = reader.ReadUInt32();
                    mesh.IndexCount = reader.ReadUInt32();
                    reader.ReadByte();
                }
                else
                {
                    uint type = reader.ReadUInt32(); //prim type
                    mesh.MaterialIndex = reader.ReadUInt16();
                    mesh.VertexBufferIndex = reader.ReadByte();
                    mesh.IndexBufferIndex = reader.ReadByte();
                    mesh.IndexStart = reader.ReadUInt32();
                    mesh.IndexCount = reader.ReadUInt32();
                    reader.ReadUInt16(); //0x10
                    reader.ReadByte(); //0x12
                    reader.ReadByte(); //0x13
                    reader.ReadByte(); //flags
                }

                Meshes.Add(new CMesh()
                {
                    Header = mesh,
                });
            }

            this.unk1 = new byte[(numMeshes + 3) / 4];
            this.unk2 = new byte[(numMeshes + 7) / 8];
            for (int i = 0; i < unk1.Length; i++)
            {
                this.unk1[i] = reader.ReadByte();
            }
            for (int i = 0; i < unk2.Length; i++)
            {
                this.unk2[i] = reader.ReadByte();
            }

            this.shortCount = reader.ReadUInt32();
            this.shorts = new ushort[this.shortCount];

            for (int i = 0; i < shortCount; i++)
            {
                this.shorts[i] = reader.ReadUInt16();
            }

            this.lodCount = reader.ReadByte();
            this.lods = new LODinfo[lodCount];

            for (int i = 0; i < lodCount; i++)
            {
                //Console.WriteLine("LOD outer: " + i);
                LODinfo info = new LODinfo();

                info.ReadInner(reader);

                this.lods[i] = info;
            }

            this.hasLODRule = reader.ReadUInt32();

            // Conditionally read the LOD rules if the flag is set to 1
            if (this.hasLODRule == 1)
            {
                this.LodRules = new LodRule[this.lodCount];
                for (int i = 0; i < this.lodCount; i++)
                {
                    this.LodRules[i] = new LodRule
                    {
                        Value = reader.ReadSingle() // SRenderModelLODRule is just a standard f32
                    };
                }
            }
            else
            {
                // Initialize empty to avoid null reference exceptions down the line
                this.LodRules = new LodRule[0];
            }

            // Map meshes to their respective LOD buckets
            for (int lodIndex = 0; lodIndex < this.lodCount; lodIndex++)
            {
                LODinfo currentLOD = this.lods[lodIndex];
                ModelLOD parsedLOD = new ModelLOD();

                if (this.hasLODRule == 1 && lodIndex < this.LodRules.Length)
                {
                    parsedLOD.Distance = this.LodRules[lodIndex].Value;
                }

                foreach (LODInner inner in currentLOD.inner)
                {
                    for (uint i = 0; i < inner.count; i++)
                    {
                        int meshIndex = this.shorts[inner.offset + i];

                        // Add the index to our LOD bucket if it isn't there already
                        if (!parsedLOD.MeshIndices.Contains(meshIndex))
                        {
                            parsedLOD.MeshIndices.Add(meshIndex);
                        }

                        // Keep your original tagging, it's still useful!
                        if (meshIndex < this.Meshes.Count)
                        {
                            this.Meshes[meshIndex].LODs.Add(lodIndex);
                        }
                    }
                }

                this.ParsedLODs.Add(parsedLOD);
            }

            Console.WriteLine();
        }

        /// <summary>
        /// Extracts only the meshes associated with LOD 0.
        /// </summary>
        public List<CMesh> GetHighestLODMeshes()
        {
            if (this.ParsedLODs.Count == 0) return new List<CMesh>();

            List<CMesh> highLodMeshes = new List<CMesh>();

            // ParsedLODs[0] contains the indices for the highest level of detail
            foreach (int index in this.ParsedLODs[0].MeshIndices)
            {
                if (index < this.Meshes.Count)
                {
                    highLodMeshes.Add(this.Meshes[index]);
                }
            }

            return highLodMeshes;
        }

        private void ReadVertexBuffer(FileReader reader)
        {
            uint numBuffers = reader.ReadUInt32();

            for (int i = 0; i < numBuffers; i++)
            {
                VertexBuffer vertexBuffer = new VertexBuffer();

                vertexBuffer.VertexCount = reader.ReadUInt32();

                uint numAttributes = reader.ReadUInt32();

                for (int j = 0; j < numAttributes; j++)
                    vertexBuffer.Components.Add(
                        reader.ReadStruct<SVertexDataComponent>());

                if (this.IsMPR || IsR11)
                {
                    vertexBuffer.NumBuffers = reader.ReadByte();

                    if (vertexBuffer.NumBuffers == 0)
                        throw new Exception(
                            $"VBUF group {i} contains zero physical buffers.");
                }
                else
                {
                    // Older formats used one physical buffer per VBUF group.
                    vertexBuffer.NumBuffers = 1;
                }

                VertexBuffers.Add(vertexBuffer);
            }
        }

        private void ReadIndexBuffer(FileReader reader)
        {
            uint numBuffers = reader.ReadUInt32();
            for (int i = 0; i < numBuffers; i++)
                IndexBuffer.Add(reader.ReadStruct<CGraphicsIndexBufferToken>());
        }

        public class VertexBuffer
        {
            public List<SVertexDataComponent> Components = new List<SVertexDataComponent>();

            public uint VertexCount;

            // Number of physical GPU vertex buffers belonging to this VBUF group.
            // MPR stores this as the byte immediately following the component list.
            public byte NumBuffers = 1;
        }

        public class CVertex
        {
            public Vector3 Position;
            public Vector3 Normal;
            public Vector2 TexCoord0;
            public Vector2 TexCoord1;
            public Vector2 TexCoord2;
            public Vector2 TexCoord3;

            public Vector4 BoneWeights = new Vector4(1, 0, 0, 0);
            public Vector4 BoneIndices = new Vector4(0);

            public Vector4 Color1 = Vector4.One;

            
            
            public bool hasTexCoord1 = false;
            

            public Vector2 BakedLightingCoord;
            public Vector4 BakedLightingTangent;
            public Vector4 BakedLightingLookup;

            public bool hasBakedLightingCoord;
            public bool hasBakedLightingTangent;
            public bool hasBakedLightingLookup;

            public Vector4 Tangent;
        }

        public class CMaterial
        {
            public string Name { get; set; }
            public string Type { get; set; }

            public CObjectId ID { get; set; }

            public uint Flags { get; set; }

            public List<string> Features = new List<string>();

            public List<CMaterialDataType> DataTypes = new List<CMaterialDataType>();

            public List<CTexture> Textures = new List<CTexture>();

            public Dictionary<string, float> Scalars = new Dictionary<string, float>();
            public Dictionary<string, int> Int = new Dictionary<string, int>();
            public Dictionary<string, int[]> Int4 = new Dictionary<string, int[]>();
            public Dictionary<string, float[]> Matrices = new Dictionary<string, float[]>();

            public Dictionary<string, Color4f> Colors = new Dictionary<string, Color4f>();
        }

        public class CMaterialDataType
        {
            public string ID;
            public string Format;
        }

        public class CMesh
        {
            public CRenderMesh Header;
            public List<CVertex> Vertices = new List<CVertex>();
            public uint[] Indices = new uint[0];

            public HashSet<int> LODs = new HashSet<int>();

            public bool hasTexCoord1 = false;
            //public bool hasTexCoord2 = false;
            //public bool hasTexCoord3 = false;

            public void SetupVertices(List<CVertex> vertices)
            {
                if (Indices.Length == 0) return;

                // 1. Find the absolute minimum and maximum indices used by this mesh
                uint minIndex = uint.MaxValue;
                uint maxIndex = uint.MinValue;

                for (int i = 0; i < Indices.Length; i++)
                {
                    if (Indices[i] < minIndex) minIndex = Indices[i];
                    if (Indices[i] > maxIndex) maxIndex = Indices[i];
                }

                // 2. Slice out only the continuous range of vertices this mesh needs
                List<CVertex> vertexList = new List<CVertex>();
                int vertexCount = (int)(maxIndex - minIndex + 1);

                for (int i = 0; i < vertexCount; i++)
                {
                    vertexList.Add(vertices[(int)(minIndex + i)]);
                }

                // 3. Remap the index buffer by subtracting the minimum index
                // This preserves vertex sharing perfectly.
                List<uint> remappedIndices = new List<uint>();
                for (int i = 0; i < Indices.Length; i++)
                {
                    remappedIndices.Add(Indices[i] - minIndex);
                }

                // Assign texture coordinate flags safely
                if (vertexList.Count > 0)
                {
                    hasTexCoord1 = vertexList[0].hasTexCoord1;
                    //hasTexCoord2 = vertexList[0].hasTexCoord2;
                    //hasTexCoord3 = vertexList[0].hasTexCoord3;
                }

                this.Vertices = vertexList;
                this.Indices = remappedIndices.ToArray();
            }
        }

        public class ModelLOD
        {
            public List<int> MeshIndices = new List<int>();
            public float Distance;
        }

        public class SSkinnedModelHeader : CChunkDescriptor
        {
            public uint unknown;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public class CRenderMesh
        {
            public ushort MaterialIndex;
            public byte VertexBufferIndex;
            public byte IndexBufferIndex;
            public uint IndexStart;
            public uint IndexCount;
            public ushort field_C; 
            public ushort field_E; //0x4000
        }

        public class CTexture
        {
            public CMaterialTextureTokenData textureTokenData;
            public string type;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public class CMaterialTextureTokenData
        {
            public CObjectId FileID;
            public STextureUsageInfo UsageInfo;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public class STextureUsageInfo
        {
            public uint Flags;
            public uint TextureFilter;
            public uint TextureWrapX;
            public uint TextureWrapY;
            public uint TextureWrapZ;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public class SModelHeader 
        {
            public uint NumOpaqueMeshes;
            public uint Num1PassTranslucentMeshes;
            public uint Num2PassTranslucentMeshes;
            public uint Num1BitMeshes;
            public uint NumAdditiveMeshes;
            public CAABox BoundingBox;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public class CGraphicsIndexBufferToken
        {
            public IndexFormat IndexType;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public class SVertexDataComponent
        {
            public uint BufferID;
            public uint Offset;
            public uint Stride;
            public VertexFormat Format;
            public EVertexComponent Type;
        }

        public enum IndexFormat
        {
            Uint16 = 1,
            Uint32 = 2,
        }

        public enum PrimtiiveType
        {
            Triangles = 3,
        }

        public enum VertexFormat
        {
            R8_UNorm = 0,
            R8_UInt = 1,
            R8_SNorm = 2,
            R8_SInt = 3,

            R16_UNorm = 4,
            R16_UInt = 5,
            R16_SNorm = 6,
            R16_SInt = 7,
            R16_Float = 8,

            RG8_UNorm = 9,
            RG8_UInt = 10,
            RG8_SNorm = 11,
            RG8_SInt = 12,

            R32_UInt = 13,
            R32_SInt = 14,
            R32_Float = 15,

            RG16_UNorm = 16,
            RG16_UInt = 17,
            RG16_SNorm = 18,
            RG16_SInt = 19,
            RG16_Float = 20,

            Format_8_8_8_8_UNorm = 21,
            Format_8_8_8_8_Uint = 22,
            RGBA8_SNorm = 23,
            RGBA8_SInt = 24,

            RGB10A2_UNorm = 25,
            RGB10A2_UInt = 26,

            RG32_UInt = 27,
            RG32_SInt = 28,
            RG32_Float = 29,

            RGBA16_UNorm = 30,
            RGBA16_UInt = 31,
            RGBA16_SNorm = 32,
            RGBA16_SInt = 33,
            Format_16_16_16_HalfSingle = 34,

            RGB32_UInt = 35,
            RGB32_SInt = 36,
            Format_32_32_32_Single = 37,

            RGBA32_UInt = 38,
            RGBA32_SInt = 39,
            Format_32_32_32_32_Single = 40,

            // Backwards-compatible aliases used by the existing code.
            Format_16_16_HalfSingle = RG16_Float,
        }

        public enum EVertexComponent
        {
            in_position = 0,
            in_normal = 1,
            in_tangent0 = 2,
            in_tangent1 = 3,
            in_tangent2 = 4,
            in_texCoord0 = 5,
            in_texCoord1 = 6,
            in_texCoord2 = 7,
            in_texCoord3 = 8,
            in_color = 9,
            in_boneIndices = 10,
            in_boneWeights = 11,
            in_bakedLightingCoord = 12,
            in_bakedLightingTangent = 13,
            in_vertInstanceParams = 14,
            in_vertInstanceColor = 15,
            in_vertTransform0 = 16,
            in_vertTransform1 = 17,
            in_vertTransform2 = 18,
            in_currentPosition = 19,
            in_VertInstanceOpacityParams = 20,
            in_VertInstanceColorIndexingParams = 21,
            in_VertInstanceOpacityIndexingParams = 22,
            in_VertInstancePaintParams = 23,
            in_BakedLightingLookup = 24,
            in_MaterialChoice0 = 25,
            in_MaterialChoice1 = 26,
            in_MaterialChoice2 = 27,
            in_MaterialChoice3 = 28,
        }

        //Meta data from PAK archive

        public class SMetaData
        {
            public uint Unknown;
            public uint GPUOffset;
            public List<SReadBufferInfo> ReadBufferInfo = new List<SReadBufferInfo>();
            public List<SBufferInfo> VertexBuffers = new List<SBufferInfo>();
            public List<SBufferInfo> IndexBuffers = new List<SBufferInfo>();
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public class SReadBufferInfo
        {
            public uint Size;
            public uint Offset;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public class SBufferInfo
        {
            public uint ReadBufferIndex;
            public uint Offset;
            public uint CompressedSize;
            public uint DecompressedSize;
        }

        // LOD stuff
        public class LODinfo
        {
            public LODInner[] inner = new LODInner[5];

            public void ReadInner(FileReader reader)
            {
                for (int i = 0; i < inner.Length; i++)
                {
                    LODInner tempinner = new LODInner();

                    tempinner.offset = reader.ReadUInt32();
                    tempinner.count = reader.ReadUInt32();

                    inner[i] = tempinner;
                }
            }
        }

        public class LODInner
        {
            public uint offset;
            public uint count;
        }

        public class LodRule
        {
            public float Value;
        }

    }
}
