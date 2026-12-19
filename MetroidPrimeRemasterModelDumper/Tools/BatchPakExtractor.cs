using AvaloniaToolbox.Core.IO;
using DKCTF;
using EvilWithin2Tool;
using ImageLibrary;
using ImageLibrary.PlatformSwizzle;
using IONET.Collada.Core.Extensibility;
using IONET.Collada.Core.Lighting;
using MetroidPrimeRemasterModelDumper.Tools;
using RetroStudioPlugin.Files.FileData;
using System;
using System.Text.Json;
//using static ImageLibrary.ImageDds;

#nullable disable

namespace MetroidPrimeRemasterModelDumper
{
    public class BatchPakExtractor
    {
        public static PAK currentPak;
        public static string savedMode = "Empty";

        //public static PAK DupeData;
        public static bool saveLODs;
        public static bool makeFolders = false;

        public static void ExtractModels(string pakFile)
        {
            var ctx = new AvaloniaToolbox.Core.FileContext()
            {
                FilePath = pakFile,
                FileName = Path.GetFileName(pakFile),
                Stream = File.OpenRead(pakFile),
            };

            PAK pak = new PAK() { FileInfo = ctx };
            pak.Load(ctx);
            currentPak = pak;
            string mode;

            if (savedMode == "Empty")
            {
                Console.WriteLine("Please specify the mode to run in: ");
                Console.WriteLine("");
                Console.WriteLine("    CMDL1 = Dump CMDL files");
                Console.WriteLine("    CMDL2 = Dump CMDL files with LODs");
                Console.WriteLine("    CHPR1 = Dump CHPR files");
                Console.WriteLine("    CHPR2 = Dump CHPR files with LODs");
                Console.WriteLine("    WMDL1 = Dump WMDL files");
                Console.WriteLine("    WMDL2 = Dump WMDL files with LODs");
                Console.WriteLine("    TXTR1 = Dump TXTR files");
                Console.WriteLine("    TXTR2 = Dump TXTR files with folders for array textures");
                Console.WriteLine("    LTPB = Light Probe Texture Bundle");
                // Console.WriteLine("    MCON = MCON test");
                Console.WriteLine("    ROOM = Dump ROOM and several related files");
                Console.WriteLine("");
                Console.WriteLine("WARNING: The way secondary and tertiary UVs are stored is not");
                Console.WriteLine("fully understood. Some UV maps may be missing or inaccurate.");
                Console.WriteLine("");

                mode = Console.ReadLine();
            }
            else
            {
                mode = savedMode;
            }

            foreach (var fileInfo in pak.files)
            {
                try
                {
                    switch (mode)
                    {
                        case "CMDL1":
                            if (fileInfo.AssetEntry.Type == "CMDL")
                                ExtractCMDL(fileInfo.FileData, fileInfo, pak);
                            savedMode = "CMDL1";
                            break;
                        case "CMDL2":
                            saveLODs = true;
                            if (fileInfo.AssetEntry.Type == "CMDL")
                                ExtractCMDL(fileInfo.FileData, fileInfo, pak);
                            savedMode = "CMDL2";
                            break;
                        case "CHPR1":
                            if (fileInfo.AssetEntry.Type == "CHPR")
                                ExtractCharacterProjectNew(fileInfo.FileData, pak, fileInfo);
                            savedMode = "CHPR1";
                            break;
                        case "CHPR2":
                            saveLODs = true;
                            if (fileInfo.AssetEntry.Type == "CHPR")
                                ExtractCharacterProjectNew(fileInfo.FileData, pak, fileInfo);
                            savedMode = "CHPR2";
                            break;
                        case "WMDL1":
                            if (fileInfo.AssetEntry.Type == "WMDL")
                                ExtractCMDL(fileInfo.FileData, fileInfo, pak);
                            savedMode = "WMDL1";
                            break;
                        case "WMDL2":
                            saveLODs = true;
                            if (fileInfo.AssetEntry.Type == "WMDL")
                                ExtractCMDL(fileInfo.FileData, fileInfo, pak);
                            savedMode = "WMDL2";
                            break;
                        case "TXTR1":
                            if (fileInfo.AssetEntry.Type == "TXTR")
                                ExtractTXTR(fileInfo.FileData, fileInfo, pak);
                            savedMode = "TXTR1";
                            break;
                        case "TXTR2":
                            makeFolders = true;
                            if (fileInfo.AssetEntry.Type == "TXTR")
                                ExtractTXTR(fileInfo.FileData, fileInfo, pak);
                            savedMode = "TXTR2";
                            break;
                        case "LTPB":
                            if (fileInfo.AssetEntry.Type == "LTPB")
                                ExtractLTPB(fileInfo.FileData, fileInfo, pak);
                            savedMode = "LTPB";
                            break;
                        /*
                    case "MCON":
                        if (fileInfo.AssetEntry.Type == "MCON")
                            ProcessModConTest(fileInfo.FileData, fileInfo, pak);
                        savedMode = "MCON";
                        break;
                        */
                        case "ROOM":
                            if (fileInfo.AssetEntry.Type == "ROOM")
                                ProcessRoomTest(fileInfo.FileData, fileInfo, pak);
                            savedMode = "ROOM";
                            break;
                    }
                }
                catch
                {
                    Console.WriteLine("Error with file " + fileInfo.AssetEntry.FileID.ToString());
                    throw;
                }
            }
        }

        #region Initial model dumping stuff
        static void ExtractCMDL(Stream stream, FileEntry Entry, PAK pak)
        {
            Console.WriteLine("Asset ID: " + Entry.AssetEntry.FileID.ToString());

            var cmdl = new CMDL(Entry.FileData);
            string modelName = Entry.AssetEntry.FileID.ToString();

            //string modelName = fileEntry.AssetEntry.FileID.ToString();
            string folder = Path.Combine(Path.GetFileNameWithoutExtension(pak.FileInfo.FilePath), "CMDL_" + modelName);

            if (!Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder);
            }

            string path = Path.Combine(folder, modelName);
            CMDLExporter.Export(cmdl, path, null, saveLODs);
        }

        static void ExtractCharacterProjectNew(Stream stream, PAK pak, FileEntry fileInfo)
        {
            CHPR chpr = new CHPR(stream);

            string pakFolder = Path.GetFileNameWithoutExtension(pak.FileInfo.FilePath);
            string projectName = "CHPR_" + fileInfo.AssetEntry.FileID;
            string projectFolder = Path.Combine(pakFolder, projectName);
            Directory.CreateDirectory(projectFolder);

            int totalModels = chpr.CharacterInfos.Sum(info => info.ModelNodes.Count);
            int processedModels = 0;
            int exportedModels = 0;
            int skippedModels = 0;

            for (int characterInfoIndex = 0; characterInfoIndex < chpr.CharacterInfos.Count; characterInfoIndex++)
            {
                var charInfo = chpr.CharacterInfos[characterInfoIndex];
                string characterInfoFolder = chpr.CharacterInfos.Count > 1
                    ? $"CharacterInfo_{characterInfoIndex:D2}"
                    : string.Empty;
                string subCharacterFolder = "NoDefaultSubChar";
                int defaultIndex = charInfo.SubCharData?.DefaultIndex ?? -1;
                if (defaultIndex >= 0 && defaultIndex < charInfo.SubCharData.SubChars.Count)
                {
                    string selectedName = charInfo.NamePool.GetString(
                        charInfo.SubCharData.SubChars[defaultIndex].Name);
                    if (!string.IsNullOrWhiteSpace(selectedName))
                        subCharacterFolder = selectedName;
                }

                foreach (var model in charInfo.ModelNodes)
                {
                    processedModels++;
                    string modelGuid = model.ModelFileGuid.ToString();
                    string modelName = charInfo.NamePool.GetString(model.Name);

                    try
                    {
                        FileEntry file = SearchForFile(modelGuid);
                        if (file?.FileData == null || file.AssetEntry == null)
                        {
                            skippedModels++;
                            Console.WriteLine($"[CHPR] Model {processedModels}/{totalModels} could not be located: name=\"{modelName}\", asset={modelGuid}; skipping.");
                            continue;
                        }

                        string folder = string.IsNullOrEmpty(characterInfoFolder)
                            ? Path.Combine(projectFolder, subCharacterFolder, file.AssetEntry.FileID.ToString())
                            : Path.Combine(projectFolder, characterInfoFolder, subCharacterFolder, file.AssetEntry.FileID.ToString());
                        Directory.CreateDirectory(folder);

                        var cmdl = new CMDL(file.FileData);
                        string outputName = string.IsNullOrWhiteSpace(modelName)
                            ? file.AssetEntry.FileID.ToString()
                            : modelName;
                        string outputPath = Path.Combine(folder, outputName);

                        CMDLExporter.Export(cmdl, outputPath, chpr, saveLODs, characterInfoIndex);
                        exportedModels++;
                        Console.WriteLine($"[CHPR] Exported model {processedModels}/{totalModels}: {modelName} ({modelGuid}).");
                    }
                    catch (Exception ex)
                    {
                        skippedModels++;
                        Console.WriteLine($"[CHPR] Model {processedModels}/{totalModels} failed; continuing with remaining references. name=\"{modelName}\", asset={modelGuid}; {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }

            for (int characterInfoIndex = 0; characterInfoIndex < chpr.CharacterInfos.Count; characterInfoIndex++)
            {
                string animationSuffix = chpr.CharacterInfos.Count > 1
                    ? $"_CharacterInfo_{characterInfoIndex:D2}"
                    : string.Empty;
                string sharedRigPath = Path.Combine(projectFolder, projectName + "_Animations" + animationSuffix);
                try
                {
                    CMDLExporter.ExportRig(sharedRigPath, chpr, characterInfoIndex);
                    bool appended = CHPRAnimationExporter.AppendToGltf(
                        sharedRigPath + ".gltf", chpr, characterInfoIndex, out string animationReport);
                    Console.WriteLine("[CHPR] Shared animation export: " + animationReport);
                    if (!appended)
                        Console.WriteLine("[CHPR] Shared rig was written, but this CharacterInfo produced no CompStream skeletal glTF channels.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[CHPR] Shared rig export failed for CharacterInfo {characterInfoIndex} without invalidating model exports: {ex.GetType().Name}: {ex.Message}");
                }
            }

            Console.WriteLine($"[CHPR] Character project extraction finished: exported={exportedModels}, skipped/failed={skippedModels}, total references={totalModels}.");
        }

        static void ExtractTXTR(Stream stream, FileEntry Entry, PAK pak)
        {
            string textureName = Entry.AssetEntry.FileID.ToString();
            string folder = Path.GetFileNameWithoutExtension(pak.FileInfo.FilePath);
            TXTR txtr = null;
            string stage = "Reading the TXTR file and constructing its parsed representation";
            long? inputStreamLength = null;

            try
            {
                try
                {
                    if (Entry.FileData != null && Entry.FileData.CanSeek)
                        inputStreamLength = Entry.FileData.Length;
                }
                catch
                {
                    // Stream length is supplemental diagnostic information only.
                }

                // Keep construction inside the try block. Parsing the HEAD/GPU chunks
                // and decompressing the GPU payload can fail before an exporter is called.
                txtr = new TXTR(Entry.FileData);

                stage = "Inspecting the TXTR header and selecting the export format";

                bool isCubemap = txtr.TextureHeader.Type == 3 || txtr.TextureHeader.Type == 8;

                bool isLightmap =
                    txtr.TextureHeader.Format == 81 ||
                    txtr.TextureHeader.Format == 82;

                bool useDds = isCubemap || isLightmap;

                bool pngUsesLayerFolder = !useDds && PngTextureExporter.RequiresLayerFolder(txtr);

                // Layered PNG textures create their own per-texture folders.
                // Retain TXTR2's folder behavior for DDS assets and single-image textures.
                if (makeFolders && txtr.TextureHeader.Type >= 2 && !pngUsesLayerFolder)
                {
                    folder = Path.Combine(folder, textureName);
                }

                Directory.CreateDirectory(folder);
                string extension = useDds ? ".dds" : ".png";
                string outputPath = Path.Combine(folder, textureName + extension);

                Console.WriteLine(
                    $"Exporting {textureName} " +
                    $"Format={txtr.TextureHeader.Format} " +
                    $"Type={txtr.TextureHeader.Type} " +
                    $"Dimensions={txtr.TextureHeader.Width}x{txtr.TextureHeader.Height}x{txtr.TextureHeader.Depth} " +
                    $"Mips={txtr.MipSizes?.Length ?? 0} " +
                    $"Layers={txtr.TextureHeader.Depth} " +
                    $"Cubemap={isCubemap} " +
                    $"Lightmap={isLightmap} " +
                    $"Output={extension}");

                stage = useDds
                    ? "Deswizzling the TXTR GPU payload and writing the DDS file"
                    : "Deswizzling/decoding the TXTR GPU payload and writing PNG output";

                if (useDds)
                {
                    DdsTextureExporter.Export(txtr, outputPath, false);
                }
                else
                {
                    ExportToPng(outputPath, txtr);
                }
            }
            catch (Exception ex)
            {
                string errorPath = Path.Combine(AppContext.BaseDirectory, "ErroredTextures.txt");
                string errorReport =
                    $"{Environment.NewLine}Texture: {textureName}" +
                    $"{Environment.NewLine}Stage: {stage}" +
                    $"{Environment.NewLine}Input stream length: {(inputStreamLength.HasValue ? inputStreamLength.Value.ToString() : "unavailable")}";

                if (txtr?.TextureHeader != null)
                {
                    errorReport +=
                        $"{Environment.NewLine}Format: {txtr.TextureHeader.Format}" +
                        $"{Environment.NewLine}Type: {txtr.TextureHeader.Type}" +
                        $"{Environment.NewLine}Dimensions: {txtr.TextureHeader.Width}x{txtr.TextureHeader.Height}x{txtr.TextureHeader.Depth}" +
                        $"{Environment.NewLine}Tile mode: {txtr.TextureHeader.TileMode}" +
                        $"{Environment.NewLine}Swizzle: {txtr.TextureHeader.Swizzle}" +
                        $"{Environment.NewLine}Mip count: {txtr.MipSizes?.Length ?? 0}" +
                        $"{Environment.NewLine}Mip sizes: {(txtr.MipSizes == null ? "unavailable" : string.Join(", ", txtr.MipSizes))}" +
                        $"{Environment.NewLine}Decompressed GPU payload: {(txtr.BufferData == null ? "unavailable" : txtr.BufferData.Length + " bytes")}";
                }
                else
                {
                    errorReport +=
                        $"{Environment.NewLine}TXTR header: unavailable (the TXTR parser did not finish constructing the object).";
                }

                errorReport += $"{Environment.NewLine}{ex}{Environment.NewLine}";

                try
                {
                    File.AppendAllText(errorPath, errorReport);
                }
                catch (Exception logException)
                {
                    Console.WriteLine(
                        $"Could not write texture error report for {textureName}: {logException}");
                }

                Console.WriteLine(
                    $"Texture export failed for {textureName} during '{stage}': {ex}");

                // Preserve the raw decompressed GPU payload when construction got far enough.
                if (txtr?.BufferData != null)
                {
                    try
                    {
                        File.WriteAllBytes(
                            Path.Combine(folder, $"{textureName}.bin"),
                            txtr.BufferData);
                    }
                    catch (Exception rawWriteException)
                    {
                        Console.WriteLine(
                            $"Could not save raw GPU data for {textureName}: {rawWriteException.Message}");
                    }
                }
            }
        }
        #endregion

        #region Room Dumping
        static void ProcessModConTest(Stream stream, FileEntry Entry, PAK pak)
        {
            var mcon = new MCON(Entry.FileData);

            Console.WriteLine("Successfully consumed a MCON: " + Entry.AssetEntry.FileID.ToString());

            if (mcon.data.visualData.waterModelCount > 0)
            {
                Console.WriteLine("Found a MCON with the second asset list populated.");
                Console.WriteLine("File ID: " + Entry.AssetEntry.FileID.ToString());
                Console.WriteLine("Package: " + pak.FileInfo.FileName.ToString());
                Console.WriteLine("Press any key to continue");
                Console.ReadKey();
            }
        }

        static void ProcessRoomTest(Stream stream, FileEntry Entry, PAK pak)
        {
            ROOM room = new ROOM(Entry.FileData);

            ConstructedRoom newRoom = ConstructedRoom.ProcessRoomForConstruction(room);

            string roomName = Entry.AssetEntry.FileID.ToString();
            string folder = Path.Combine(Path.GetFileNameWithoutExtension(pak.FileInfo.FilePath), roomName);
            if (!Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder);
            }

            RoomInfoPrinter.PrintParsedObjects(folder, newRoom);
            RoomInfoPrinter.PrintStaticLights(folder, newRoom);
            MCONExporter.ExportRoom(newRoom, folder, false);

            Console.WriteLine("Successfully consumed a ROOM: " + Entry.AssetEntry.FileID.ToString());
        }

        static void ExtractLTPB(Stream stream, FileEntry Entry, PAK pak)
        {
            var ltpb = new LTPB(Entry.FileData);
            string lightProbeName = Entry.AssetEntry.FileID.ToString();

            string folder = Path.Combine(
                Path.GetFileNameWithoutExtension(pak.FileInfo.FilePath),
                "LTPB_" + lightProbeName);

            if (!Directory.Exists(folder))
                Directory.CreateDirectory(folder);

            for (int i = 0; i < ltpb.lightProbeBundles.Count; i++)
            {
                var bundle = ltpb.lightProbeBundles[i];
                string textureName = $"{lightProbeName}_{i:D4}";
                bool isCubemap = bundle.texture.TextureHeader.Type == 3 ||
                                  bundle.texture.TextureHeader.Type == 8;
                bool isLightmap = bundle.texture.TextureHeader.Format == 81 ||
                                  bundle.texture.TextureHeader.Format == 82;
                bool useDds = isCubemap || isLightmap;
                string extension = useDds ? ".dds" : ".png";
                string path = Path.Combine(folder, $"{textureName}.txtr{extension}");

                try
                {
                    if (useDds)
                        DdsTextureExporter.Export(bundle.texture, path, false);
                    else
                        ExportLTPBToPng(path, bundle.texture);
                }
                catch (Exception ex)
                {
                    File.AppendAllText(
                        Path.Combine(folder, "ErroredTextures.txt"),
                        $"{Environment.NewLine}{textureName}     " +
                        $"Format: {bundle.texture.TextureHeader.Format}     " +
                        $"Type: {bundle.texture.TextureHeader.Type}{Environment.NewLine}{ex}");
                    File.WriteAllBytes(
                        Path.Combine(folder, $"{textureName}.bin"),
                        bundle.texture.BufferData ?? Array.Empty<byte>());
                }
            }

            Console.WriteLine(
                $"LTPB {lightProbeName}: parsed {ltpb.lightProbeBundles.Count} embedded textures.");
        }
        #endregion

        #region Image Handling
        static void ExportToPng(string outputPath, TXTR txtr)
        {
            PngTextureExporter.Export(txtr, outputPath);
        }

        static void ExportLTPBToPng(string outputPath, TXTR txtr)
        {
            PngTextureExporter.Export(txtr, outputPath);
        }

        static void ExtractTXTRDDS(Stream stream, FileEntry Entry, PAK pak, bool useLayerFolders)
        {
            var txtr = new TXTR(Entry.FileData);

            string textureName =
                Entry.AssetEntry.FileID.ToString();

            string pakFolder = Path.GetFileNameWithoutExtension(pak.FileInfo.FilePath);

            string folder = Path.Combine(pakFolder);

            bool layered = txtr.TextureHeader.Type == 3 || txtr.TextureHeader.Type >= 4;

            if (useLayerFolders && layered)
            {
                folder = Path.Combine(folder, textureName);
            }

            if (!Directory.Exists(folder))
                Directory.CreateDirectory(folder);

            string outputPath = Path.Combine(folder, $"{textureName}.txtr.dds");

            try
            {
                Console.WriteLine($"Exporting {textureName} " + $"Format={txtr.TextureHeader.Format} " + $"Type={txtr.TextureHeader.Type} " + $"Layers={txtr.TextureHeader.Depth}");
                DdsTextureExporter.Export(txtr, outputPath, false);
                Console.WriteLine($"Finished DDS export: {outputPath}");
            }
            catch (Exception ex)
            {
                string errorPath = Path.Combine(folder, "ErroredTextures.txt");

                File.AppendAllText(errorPath, $"{Environment.NewLine}" + $"{textureName}     " + $"Format: {txtr.TextureHeader.Format}     " + $"Type: {txtr.TextureHeader.Type}" + $"{Environment.NewLine}" + ex);

                /*
                 * Keep your existing fallback behavior so a bad/unsupported texture
                 * still gives you the raw GPU data for investigation.
                 */
                File.WriteAllBytes(Path.Combine(folder, $"{textureName}.bin"), txtr.BufferData ?? Array.Empty<byte>());
            }
        }
        #endregion

        #region File gathering
        public static FileEntry SearchForFile(string FileID)
        {
            foreach (var fileInfo in currentPak.files)
            {
                if (fileInfo.AssetEntry.FileID.ToString() == FileID)
                {
                    return fileInfo;
                }
            }

            // If it reaches here, in theory, the file isn't in the pak.
            // If this is the case, time to consult the manifest!

            return LocateFile(FileID);
        }

        public static FileEntry LocateFile(string ModelName)
        {
            string ManifestContent = File.ReadAllText(AppContext.BaseDirectory + "/FileManifest.json");
            ManifestSerializableEntry[] manifestEntries = JsonSerializer.Deserialize<ManifestSerializableEntry[]>(ManifestContent);
            //Console.WriteLine("Total manifest entries: " + manifestEntries.Count());

            FileEntry TargetedFile = new FileEntry();

            foreach (var entry in manifestEntries)
            {
                for (int c = 0; c < entry.Files.Count(); c++)
                {
                    if (entry.Files[c] == ModelName)
                    {
                        TargetedFile = FetchFile(entry.PakPath, ModelName);
                        break;
                    }
                }
            }

            return TargetedFile;
        }

        public static FileEntry FetchFile(string pakFile, string ModelName)
        {
            FileEntry TargetedFile = new FileEntry();

            var ctx = new AvaloniaToolbox.Core.FileContext()
            {
                FilePath = pakFile,
                FileName = Path.GetFileName(pakFile),
                Stream = File.OpenRead(pakFile),
            };

            PAK pak = new PAK() { FileInfo = ctx };
            pak.Load(ctx);

            foreach (var fileInfo in pak.files)
            {
                if (fileInfo.AssetEntry.FileID.ToString() == ModelName)
                {
                    TargetedFile = fileInfo;
                    break;
                }
            }
            return TargetedFile;
        }

        public static string LocateParentPak(string TextureName)
        {
            string ManifestContent = File.ReadAllText(AppContext.BaseDirectory + "/FileManifest.json");
            ManifestSerializableEntry[] manifestEntries = JsonSerializer.Deserialize<ManifestSerializableEntry[]>(ManifestContent);
            //Console.WriteLine("Total manifest entries: " + manifestEntries.Count());
            string TargetedFileParent = null;

            bool foundFile = false;

            for (int i = 0; i < manifestEntries.Length; i++)
            {
                for (int c = 0; c < manifestEntries[i].Files.Count(); c++)
                {
                    if (manifestEntries[i].Files[c] == TextureName)
                    {
                        TargetedFileParent = manifestEntries[i].PakName;
                        foundFile = true;
                        break;
                    }
                }
            }

            if (!foundFile)
            {
                //Console.WriteLine("Unable to find file");
                TargetedFileParent = null;
            }

            return TargetedFileParent;
        }
        #endregion

        #region Debugging
        static void GetRoomIDAndName(Stream stream, FileEntry Entry, PAK pak)
        {

            foreach (var tag in pak.PakData.NameTagEntries)
            {
                Console.WriteLine(tag.FileID.Type);

                if (tag.FileID.Type == "MOOR") // because this is backwards for some reason
                {
                    if (!File.Exists(AppContext.BaseDirectory + "/RoomIDs.txt"))
                    {
                        string brokenTex;
                        brokenTex = tag.Name.ToString() + " = " + tag.FileID.Objectid.ToString() + ",";

                        File.WriteAllText(AppContext.BaseDirectory + "/RoomIDs.txt", brokenTex);
                        break;
                    }
                    else
                    {
                        string brokenTexCont;
                        brokenTexCont = Environment.NewLine + tag.Name.ToString() + " = " + tag.FileID.Objectid.ToString() + ",";

                        File.AppendAllText(AppContext.BaseDirectory + "/RoomIDs.txt", brokenTexCont);
                        break;
                    }
                }
            }
        }
        #endregion
    }
}