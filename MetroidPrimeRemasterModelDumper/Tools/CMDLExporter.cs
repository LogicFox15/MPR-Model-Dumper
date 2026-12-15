using AvaloniaToolbox.Core;
using DKCTF;
using IONET;
using IONET.Collada.Core.Geometry;
using IONET.Collada.Core.Scene;
using IONET.Collada.Core.Transform;
using IONET.Core;
using IONET.Core.Model;
using IONET.Core.Skeleton;
using MetroidPrimeRemasterModelDumper;
using RetroStudioPlugin.Files.FileData;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;

#nullable disable

namespace EvilWithin2Tool
{
    public class CMDLExporter
    {
        /// <summary>
        /// Exports a mesh-free glTF containing the shared CHPR skeleton. This is
        /// the target that a later animation exporter can populate with clips.
        /// </summary>
        public static void ExportRig(string path, CHPR charProject, int characterInfoIndex = 0)
        {
            if (charProject == null || charProject.CharacterInfos.Count == 0)
                throw new ArgumentException("Cannot export a shared rig without CHPR CharacterInfo.", nameof(charProject));
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("A shared-rig output path is required.", nameof(path));
            if (characterInfoIndex < 0 || characterInfoIndex >= charProject.CharacterInfos.Count)
                throw new ArgumentOutOfRangeException(nameof(characterInfoIndex));

            CHPR.CharacterInfo characterInfo = charProject.CharacterInfos[characterInfoIndex];
            IOScene scene = new IOScene();
            IOModel model = new IOModel();
            scene.Models.Add(model);

            List<IOBone> bones = BuildBones(characterInfo);
            foreach (IOBone bone in bones)
            {
                if (bone.Parent == null)
                    model.Skeleton.RootBones.Add(bone);
            }

            string outputFile = path.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase) ? path : path + ".gltf";
            string outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputFile));
            if (!string.IsNullOrEmpty(outputDirectory))
                Directory.CreateDirectory(outputDirectory);

            IOManager.ExportScene(scene, outputFile, new ExportSettings
            {
                Optimize = false
            });
            Console.WriteLine($"[CHPR] Shared rig exported: {outputFile} (nodes={bones.Count}).");
        }

        private static List<IOBone> BuildBones(CHPR.CharacterInfo characterInfo)
        {
            var bones = new List<IOBone>(characterInfo.Bones.Count);
            foreach (CHPR.BoneData bone in characterInfo.Bones)
            {
                if (!Matrix4x4.Decompose(bone.LocalTransform, out Vector3 scale,
                        out Quaternion rotation, out Vector3 translation))
                {
                    scale = Vector3.One;
                    rotation = Quaternion.Identity;
                    translation = Vector3.Zero;
                }

                bones.Add(new IOBone
                {
                    Name = bone.Name,
                    Rotation = rotation,
                    Scale = scale,
                    Translation = translation
                });
            }

            var firstBoneByName = new Dictionary<string, IOBone>(StringComparer.Ordinal);
            foreach (IOBone bone in bones)
            {
                if (bone.Name != null && !firstBoneByName.ContainsKey(bone.Name))
                    firstBoneByName.Add(bone.Name, bone);
            }

            for (int i = 0; i < bones.Count; i++)
            {
                string parentName = characterInfo.Bones[i].Parent;
                if (parentName == null)
                    continue;

                if (firstBoneByName.TryGetValue(parentName, out IOBone parent) &&
                    !ReferenceEquals(parent, bones[i]))
                    parent.AddChild(bones[i]);
            }

            // The absolute skeleton may omit root.move even though CompStream
            // targets it by name. Add it only when AnimContext confirms it exists.
            if (!firstBoneByName.ContainsKey("root.move") &&
                HasAnimationNodeName(characterInfo, "root.move"))
            {
                IOBone rootMove = new IOBone
                {
                    Name = "root.move",
                    Rotation = Quaternion.Identity,
                    Scale = Vector3.One,
                    Translation = Vector3.Zero
                };

                List<IOBone> existingRoots = bones
                    .Where(bone => bone.Parent == null)
                    .ToList();
                foreach (IOBone root in existingRoots)
                    rootMove.AddChild(root);

                bones.Insert(0, rootMove);
                Console.WriteLine($"[CHPR] Added synthetic root.move above {existingRoots.Count} rig root(s).");
            }

            return bones;
        }

        private static bool HasAnimationNodeName(CHPR.CharacterInfo characterInfo, string targetName)
        {
            CHPR.SNodeSet nodeSet = characterInfo?.AnimContext?.NodeSet;
            if (nodeSet?.NodeIDs == null || characterInfo.NamePool == null)
                return false;

            for (int i = 0; i < nodeSet.NodeIDs.Length; i++)
            {
                string nodeName = characterInfo.NamePool.GetString(nodeSet.NameSet, i);
                if (string.Equals(nodeName, targetName, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        public static void Export(CMDL cmdl, string path, CHPR charProject = null, bool saveLODs = false, int characterInfoIndex = 0)
        {
            IOScene ioscene = new IOScene();

            IOModel iomodel = new IOModel();
            ioscene.Models.Add(iomodel);

            CHPR.CharacterInfo characterInfo = null;
            if (charProject != null)
            {
                if (characterInfoIndex < 0 || characterInfoIndex >= charProject.CharacterInfos.Count)
                    throw new ArgumentOutOfRangeException(nameof(characterInfoIndex));
                characterInfo = charProject.CharacterInfos[characterInfoIndex];
            }

            List<IOMaterial> materials = new List<IOMaterial>();
            foreach (var mat in cmdl.Materials)
            {
                materials.Add(new IOMaterial()
                {
                    Name = mat.Name,
                    Label = mat.Name,
                });
            }
            ioscene.Materials.AddRange(materials);

            if (characterInfo != null)
            {
                List<IOBone> iobones = BuildBones(characterInfo);
                foreach (IOBone iobone in iobones)
                {
                    if (iobone.Parent == null)
                        iomodel.Skeleton.RootBones.Add(iobone);
                }
            }
            else
            {
                iomodel.Skeleton.RootBones.Add(new IOBone()
                {
                    Name = "Root",
                });
            }

            List<CMDL.CMesh> ExportMeshes;

            if (saveLODs)
            {
                ExportMeshes = cmdl.Meshes;
            }
            else
            {
                ExportMeshes = cmdl.GetHighestLODMeshes();
            }

            int MatName = 0;
            foreach (var mesh in ExportMeshes)
            {
                var mat = cmdl.Materials[mesh.Header.MaterialIndex];

                IOMesh iomesh = new IOMesh();
                iomesh.Name = $"Mesh{iomodel.Meshes.Count}_{mat.Name}";
                //iomesh.Name = $"Mesh{iomodel.Meshes.Count}_LOD{mesh.parentLOD}";
                iomodel.Meshes.Add(iomesh);

                foreach (var vert in mesh.Vertices)
                {
                    var iovertex = new IOVertex()
                    {
                        Position = new System.Numerics.Vector3(
                            vert.Position.X,
                            vert.Position.Y,
                            vert.Position.Z),
                        Normal = new System.Numerics.Vector3(
                            vert.Normal.X,
                            vert.Normal.Y,
                            vert.Normal.Z),
                        Tangent = new System.Numerics.Vector3(
                            vert.Tangent.X,
                            vert.Tangent.Y,
                            vert.Tangent.Z),
                    };
                    iomesh.Vertices.Add(iovertex);

                    Vector2 bakedLightingCoord;


                    iovertex.SetUV(vert.TexCoord0.X, vert.TexCoord0.Y, 0);

                    if (!mesh.hasTexCoord1)
                    {
                        iovertex.SetUV(vert.TexCoord1.X, vert.TexCoord1.Y, 3);
                    }
                    else
                    {
                        iovertex.SetUV(vert.TexCoord1.X, vert.TexCoord1.Y, 1);
                        iovertex.SetUV(vert.TexCoord2.X, vert.TexCoord2.Y, 2);

                        iovertex.SetUV(vert.TexCoord3.X, vert.TexCoord3.Y, 3);
                    }

                    iovertex.SetColor(
                        vert.Color1.X,
                        vert.Color1.Y,
                        vert.Color1.Z,
                        vert.Color1.W, 0);

                    for (int j = 0; j < 4; j++)
                    {
                        if (vert.BoneWeights[j] == 0 || characterInfo == null)
                            continue;

                        var boneIdx = (int)vert.BoneIndices[j];
                        if (boneIdx < 0 || boneIdx >= characterInfo.SkinnedBones.Count)
                            throw new InvalidDataException($"CMDL vertex bone palette index {boneIdx} is outside CharacterInfo {characterInfoIndex}'s {characterInfo.SkinnedBones.Count}-entry skin palette.");
                        var boneName = characterInfo.SkinnedBones[boneIdx];

                        iovertex.Envelope.Weights.Add(new IOBoneWeight()
                        {
                            BoneName = boneName,
                            Weight = vert.BoneWeights[j],
                        });
                    }

                    iovertex.Envelope.NormalizeByteType();
                }

                IOPolygon iopoly = new IOPolygon();
                iomesh.Polygons.Add(iopoly);

                iopoly.MaterialName = "Material_" + MatName++;

                iomesh.TransformVertices(Matrix4x4.Identity);

                for (int i = 0; i < mesh.Indices.Length; i++)
                    iopoly.Indicies.Add((int)mesh.Indices[i]);
            }

            string materialTXT = "Texture IDs: ";

            List<CMDL.CMaterial> mats = new List<CMDL.CMaterial>();

            if (cmdl.Materials.Count > 0)
            {
                foreach (var mat in cmdl.Materials)
                {
                    mats.Add(mat);
                }
            }

            CMDL.CMaterial[] cleanMats = mats.Distinct().ToArray();

            foreach (var mat in cleanMats)
            {
                materialTXT += (System.Environment.NewLine + "Material: " + mat.Name);
                foreach (var texture in mat.Textures)
                {
                    materialTXT += System.Environment.NewLine + "UV Map: " + texture.textureTokenData.UsageInfo.Flags.ToString() +"     Type: " + texture.type.ToString() + "     " + texture.textureTokenData.FileID.ToString();
                    string parentName = BatchPakExtractor.LocateParentPak(texture.textureTokenData.FileID.ToString());
                    materialTXT += "     Location: " + parentName;
                }
                
                foreach (var scalar in mat.Scalars)
                {
                    materialTXT += (System.Environment.NewLine + "Scalar Type: " + scalar.Key + "     Value: " + scalar.Value.ToString());
                }

                foreach (var i in mat.Int)
                {
                    materialTXT += (System.Environment.NewLine + "Integer Type: " + i.Key + "     Value: " + i.Value.ToString());
                }

                foreach (var i4 in mat.Int4)
                {
                    materialTXT += (System.Environment.NewLine + "Integer 4 Type: " + i4.Key);
                    materialTXT += (System.Environment.NewLine + i4.Value[0]);
                    materialTXT += (System.Environment.NewLine + i4.Value[1]);
                    materialTXT += (System.Environment.NewLine + i4.Value[2]);
                    materialTXT += (System.Environment.NewLine + i4.Value[3]);
                }

                foreach (var matrix in mat.Matrices)
                {
                    materialTXT += (System.Environment.NewLine + "Matrix Type: " + matrix.Key);
                    materialTXT += (System.Environment.NewLine + matrix.Value[0].ToString() + ", " + matrix.Value[1].ToString() + ", " + matrix.Value[2].ToString() + ", " + matrix.Value[3].ToString());
                    materialTXT += (System.Environment.NewLine + matrix.Value[4].ToString() + ", " + matrix.Value[5].ToString() + ", " + matrix.Value[6].ToString() + ", " + matrix.Value[7].ToString());
                    materialTXT += (System.Environment.NewLine + matrix.Value[8].ToString() + ", " + matrix.Value[9].ToString() + ", " + matrix.Value[10].ToString() + ", " + matrix.Value[11].ToString());
                    materialTXT += (System.Environment.NewLine + matrix.Value[12].ToString() + ", " + matrix.Value[13].ToString() + ", " + matrix.Value[14].ToString() + ", " + matrix.Value[15].ToString());
                }
                
                foreach (var color in mat.Colors)
                {
                    materialTXT += (System.Environment.NewLine + "Color Type: " + color.Key);
                    materialTXT += (System.Environment.NewLine + "R: " + color.Value.R.ToString());
                    materialTXT += (System.Environment.NewLine + "G: " + color.Value.G.ToString());
                    materialTXT += (System.Environment.NewLine + "B: " + color.Value.B.ToString());
                    materialTXT += (System.Environment.NewLine + "A: " + color.Value.A.ToString());
                }
                materialTXT += System.Environment.NewLine;
            }

            File.WriteAllText(path + ".txt", materialTXT);

            IOManager.ExportScene(ioscene, path + ".gltf", new ExportSettings()
            {
            });
        }

        public void PrintMaterialTextFIle()
        {

        }


    }

    class ModelLod
    {
        public BitArray Meshes;
        public float? Distance;
    }
}
