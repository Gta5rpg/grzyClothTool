using CodeWalker.GameFiles;
using CodeWalker.GameFiles;
using CodeWalker.Utils;
using grzyClothTool.Constants;
using grzyClothTool.Models;
using grzyClothTool.Models.Drawable;
using grzyClothTool.Views;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using static grzyClothTool.Enums;

namespace grzyClothTool.Helpers;

public class BuildResourceHelper
{
    private Addon _addon;
    private int _number;
    private readonly string _projectName;
    private string _buildPath;
    private readonly string _baseBuildPath;
    private readonly bool _splitAddons;
    private readonly IProgress<int> _progress;

    private readonly string _buildTempFolderPath;
    private readonly bool shouldUseNumber = false;

    private readonly List<string> firstPersonFiles = [];
    private BuildResourceType _buildResourceType;

    // drawables of the currently built resource - either the whole addon, or a chunk of it (FiveM 128 split)
    private List<GDrawable> _buildDrawables = [];
    private int _chunkOffset;

    // FiveM engine only supports 128 drawables per category, other targets support 256
    private int DrawableLimit => _buildResourceType == BuildResourceType.FiveM
        ? GlobalConstants.MAX_DRAWABLES_IN_ADDON_FIVEM
        : GlobalConstants.MAX_DRAWABLES_IN_ADDON_LIMIT;

    public BuildResourceHelper(string name, string path, IProgress<int> progress, BuildResourceType resourceType, bool splitAddons)
    {
        _projectName = name;
        _buildPath = path;
        _baseBuildPath = path; // store base build path, as we will be modyfiyng _buildPath, when splitting addons
        _progress = progress;
        _buildResourceType = resourceType;
        _splitAddons = splitAddons;

        // number the resources when more than one will be generated (multiple addons or FiveM chunk split)
        shouldUseNumber = MainWindow.AddonManager.Addons.Sum(GetChunkCount) > 1;

        var buildParentDir = Path.GetDirectoryName(_baseBuildPath);
        Directory.CreateDirectory(_baseBuildPath);
        _buildTempFolderPath = Path.Combine(buildParentDir, "buildtemp");
        Directory.CreateDirectory(_buildTempFolderPath);
    }

    public void SetAddon(Addon addon)
    {
        _addon = addon;
        _buildDrawables = [.. addon.Drawables];
        _chunkOffset = 0;
    }

    /// <summary>
    /// Sets a chunk of an addon as the current build unit. Each chunk holds up to DrawableLimit
    /// drawables per category, numbered locally from 0 (drawable numbers are per-category, so
    /// chunk membership and local number are derived from Number directly).
    /// </summary>
    public void SetAddonChunk(Addon addon, int chunkIndex)
    {
        _addon = addon;
        _chunkOffset = chunkIndex * DrawableLimit;
        _buildDrawables = addon.Drawables.Where(x => x.Number / DrawableLimit == chunkIndex).ToList();
    }

    /// <summary>
    /// How many resources the addon has to be split into for the current resource type.
    /// </summary>
    public int GetChunkCount(Addon addon)
    {
        return addon.Drawables.Count == 0 ? 1 : addon.Drawables.Max(x => x.Number) / DrawableLimit + 1;
    }

    // drawable name with a chunk-local number (matches GDrawable.SetDrawableName naming)
    private static string GetDrawableBuildName(GDrawable d, int chunkOffset)
    {
        string name = $"{d.TypeName}_{d.Number - chunkOffset:D3}";
        return d.IsProp ? name : $"{name}_{(d.HasSkin ? "r" : "u")}";
    }

    public void SetNumber(int number)
    {
        _number = number;
    }

    public void UpdateBuildPath()
    {
        _buildPath = Path.Combine(_baseBuildPath, GetProjectName());
    }

    public string GetProjectName(int? number = null)
    {
        number ??= _number;
        return shouldUseNumber ? $"{_projectName}_{number:D2}" : _projectName;
    }
    

    #region FiveM


    private async Task BuildFiveMFilesAsync(SexType sex, byte[] ymtBytes, int counter)
    {
        var pedName = GetPedName(sex);
        var projectName = GetProjectName(counter);

        // capture chunk state synchronously - instance state can be changed for the next chunk while this task is awaiting
        var chunkOffset = _chunkOffset;
        var drawables = _buildDrawables.Where(x => x.Sex == sex).OrderBy(x => x.Number).ToList();

        var streamDirectory = Path.Combine(_buildPath, "stream");
        Directory.CreateDirectory(streamDirectory);

        var yddPathsDict = await BatchResaveYdd(drawables, maxParallelism: 4, progress: _progress);

        var fileOperations = new List<Task>();

        var ymtPath = Path.Combine(streamDirectory, $"{pedName}_{projectName}.ymt");
        fileOperations.Add(File.WriteAllBytesAsync(ymtPath, ymtBytes));

        foreach (var d in drawables)
        {
            var tempYddPath = yddPathsDict[d];

            var drawablePedName = d.IsProp ? $"{pedName}_p" : pedName;

            var folderPath = SimplePathBuilder.BuildPath(d, _buildPath, _buildResourceType);
            Directory.CreateDirectory(folderPath);

            var localName = GetDrawableBuildName(d, chunkOffset);
            var prefix = RemoveInvalidChars($"{drawablePedName}_{projectName}^");
            var finalPath = Path.Combine(folderPath, $"{prefix}{localName}{Path.GetExtension(d.FullFilePath)}");
            fileOperations.Add(FileHelper.CopyAsync(tempYddPath, finalPath));

            if (!string.IsNullOrEmpty(d.ClothPhysicsPath))
            {
                fileOperations.Add(FileHelper.CopyAsync(d.FullClothPhysicsPath, Path.Combine(folderPath, $"{prefix}{localName}{Path.GetExtension(d.ClothPhysicsPath)}")));
            }

            if (!string.IsNullOrEmpty(d.FirstPersonPath))
            {
                //todo: this probably shouldn't be hardcoded to "_1", handle it when there is option to add more alternate drawable versions
                fileOperations.Add(FileHelper.CopyAsync(d.FullFirstPersonPath, Path.Combine(folderPath, $"{prefix}{localName}_1{Path.GetExtension(d.FirstPersonPath)}")));

                var name = $"{prefix}{localName}".Replace("^", "/");
                firstPersonFiles.Add(name);
            }

            foreach (var t in d.Textures)
            {
                var buildName = RemoveInvalidChars(t.GetBuildName(d.Number - chunkOffset));
                var finalTexPath = Path.Combine(folderPath, $"{prefix}{buildName}.ytd");

                byte[]? txtBytes = null;
                if (t.IsOptimizedDuringBuild)
                {
                    txtBytes = await ImgHelper.Optimize(t);
                    if (txtBytes == null)
                    {
                        LogHelper.Log($"Skipping corrupted texture: {t.DisplayName}", LogType.Warning);
                        continue;
                    }
                    fileOperations.Add(File.WriteAllBytesAsync(finalTexPath, txtBytes));
                }
                else
                {
                    if(t.Extension != ".ytd")
                    {
                        txtBytes = await ImgHelper.Optimize(t, true);
                        if (txtBytes == null)
                        {
                            LogHelper.Log($"Skipping corrupted texture: {t.DisplayName}", LogType.Warning);
                            continue;
                        }
                    }
                    else
                    {
                        txtBytes = await FileHelper.ReadAllBytesAsync(t.FullFilePath);
                    }

                    fileOperations.Add(File.WriteAllBytesAsync(finalTexPath, txtBytes));
                }
            }
        }

        int completedTasks = 0;
        int lastReportedProgress = 0;

        var runningTasks = fileOperations.ToList(); // Start all file operations
        int totalTasks = runningTasks.Count;

        while (completedTasks < totalTasks)
        {
            Task finishedTask = await Task.WhenAny(runningTasks);
            completedTasks++;

            if (completedTasks - lastReportedProgress >= 20 || runningTasks.Count == 0)
            {
                _progress.Report(completedTasks - lastReportedProgress);
                lastReportedProgress = completedTasks;
            }
        }

        await Task.Run(() =>
            {
                var generated = GenerateCreatureMetadata(drawables, chunkOffset);
                generated?.Save(streamDirectory + "/mp_creaturemetadata_" + GetGenderLetter(sex) + "_" + projectName + ".ymt");
            }
        );
    }

    public async Task BuildFiveMResource()
    {
        CleanupBuildOutputDirectory();

        int counter = 1;
        var metaFiles = new List<string>();
        var tasks = new List<Task>();


        // this could be merged into one if, but I prefer to keep it separate for readability
        if (_splitAddons)
        {
            foreach (var selectedAddon in MainWindow.AddonManager.Addons)
            {
                // fivem only supports 128 drawables per category, split each addon into chunks of 128
                for (int chunk = 0; chunk < GetChunkCount(selectedAddon); chunk++)
                {
                    SetAddonChunk(selectedAddon, chunk);
                    SetNumber(counter);
                    UpdateBuildPath();

                    AddBuildTasksForSex(selectedAddon, SexType.male, tasks, metaFiles, counter);
                    AddBuildTasksForSex(selectedAddon, SexType.female, tasks, metaFiles, counter);

                    await Task.WhenAll(tasks);
                    BuildFirstPersonAlternatesMeta();
                    BuildPedAlternativeVariationsMeta();
                    BuildFxManifest(metaFiles);

                    counter++;

                    // we don't have to clear firstpersonalternates meta files, because they are cleared in BuildFxManifest
                    metaFiles.Clear();
                    tasks.Clear();
                }
            }
        }
        else
        {
            foreach (var selectedAddon in MainWindow.AddonManager.Addons)
            {
                // fivem only supports 128 drawables per category, split each addon into chunks of 128
                for (int chunk = 0; chunk < GetChunkCount(selectedAddon); chunk++)
                {
                    SetAddonChunk(selectedAddon, chunk);
                    SetNumber(counter);

                    AddBuildTasksForSex(selectedAddon, SexType.male, tasks, metaFiles, counter);
                    AddBuildTasksForSex(selectedAddon, SexType.female, tasks, metaFiles, counter);

                    counter++;
                }
            }

            await Task.WhenAll(tasks);
            BuildFirstPersonAlternatesMeta();
            BuildPedAlternativeVariationsMeta();
            BuildFxManifest(metaFiles);
        }

        CleanupBuildTempDirectory();
    }

    private void BuildFxManifest(List<string> metaFiles)
    {
        StringBuilder contentBuilder = new();
        contentBuilder.AppendLine("-- This resource was generated by grzyClothTool :)");
        contentBuilder.AppendLine($"-- {GlobalConstants.DISCORD_INVITE_URL}");
        contentBuilder.AppendLine();
        contentBuilder.AppendLine("fx_version 'cerulean'");
        contentBuilder.AppendLine("game 'gta5'");
        contentBuilder.AppendLine("author 'grzyClothTool'");
        contentBuilder.AppendLine();
        contentBuilder.AppendLine("files {");

        var filesSectionBuilder = new StringBuilder();
        filesSectionBuilder.Append(string.Join(",\n  ", metaFiles.Select(f => $"'{f}'")));

        if (firstPersonFiles.Count > 0)
        {
            filesSectionBuilder.Append($",\n  'first_person_alternates_{_projectName}.meta'");
        }

        var projectName = GetProjectName();
        var pedAltVarPath = Path.Combine(_buildPath, $"pedalternativevariations_{projectName}.meta");
        var hasPedAltVar = File.Exists(pedAltVarPath);
        if (hasPedAltVar)
        {
            filesSectionBuilder.Append($",\n  'pedalternativevariations_{projectName}.meta'");
        }

        contentBuilder.AppendLine($"  {filesSectionBuilder}");

        contentBuilder.AppendLine("}");
        contentBuilder.AppendLine();

        foreach (var file in metaFiles)
        {
            contentBuilder.AppendLine($"data_file 'SHOP_PED_APPAREL_META_FILE' '{file}'");
        }

        if (firstPersonFiles.Count > 0)
        {
            contentBuilder.AppendLine($"data_file 'PED_FIRST_PERSON_ALTERNATE_DATA' 'first_person_alternates_{_projectName}.meta'");
        }

        if (hasPedAltVar)
        {
            contentBuilder.AppendLine($"data_file 'ALTERNATE_VARIATIONS_FILE' 'pedalternativevariations_{projectName}.meta'");
        }

        var finalPath = Path.Combine(_buildPath, "fxmanifest.lua");
        File.WriteAllText(finalPath, contentBuilder.ToString());

        //clear firstPerson files
        firstPersonFiles.Clear();
    }

    #endregion

    #region AltV

    public async Task BuildAltVResource()
    {
        CleanupBuildOutputDirectory();

        int counter = 1;
        var metaFiles = new List<string>();
        var tasks = new List<Task>();

        if (_splitAddons)
        {
            foreach (var selectedAddon in MainWindow.AddonManager.Addons)
            {
                SetAddon(selectedAddon);
                SetNumber(counter);
                UpdateBuildPath();

                AddBuildTasksForSex(selectedAddon, SexType.male, tasks, metaFiles, counter);
                AddBuildTasksForSex(selectedAddon, SexType.female, tasks, metaFiles, counter);

                counter++;

                await Task.WhenAll(tasks);
                BuildAltVTomls(metaFiles);

                metaFiles.Clear();
                tasks.Clear();
            }
        }
        else
        {
            foreach (var selectedAddon in MainWindow.AddonManager.Addons)
            {
                SetAddon(selectedAddon);
                SetNumber(counter);

                AddBuildTasksForSex(selectedAddon, SexType.male, tasks, metaFiles, counter);
                AddBuildTasksForSex(selectedAddon, SexType.female, tasks, metaFiles, counter);

                counter++;
            }

            await Task.WhenAll(tasks);
            BuildAltVTomls(metaFiles);
        }

        CleanupBuildTempDirectory();
    }

    private async Task BuildAltVFilesAsync(SexType sex, byte[] ymtBytes, int counter)
    {
        var pedName = GetPedName(sex);
        var projectName = GetProjectName(counter);

        var drawables = _addon.Drawables.Where(x => x.Sex == sex).ToList();
        var drawableGroups = drawables.Select((x, i) => new { Index = i, Value = x })
                                       .GroupBy(x => x.Value.Number / GlobalConstants.MAX_DRAWABLES_IN_ADDON)
                                       .Select(x => x.Select(v => v.Value).ToList())
                                       .ToList();

        // Prepare all directory paths first to minimize file system access
        var genderFolderName = sex == SexType.male ? $"{projectName}_male.rpf" : $"{projectName}_female.rpf";

        //Describe the 3 levels of a AltV clothes resource
        var firstLevelFolder = Path.Combine(_buildPath, "stream");
        var secondLevelFolder = Path.Combine(_buildPath, "stream", genderFolderName);
        var thirdLevelFolder = Path.Combine(_buildPath, "stream", genderFolderName, $"{pedName}_{projectName}");

        var directoriesToEnsure = new List<string> {
            firstLevelFolder, //First level is the stream folder
            secondLevelFolder,
            thirdLevelFolder
        };

        string thirdLevelPropFolder = null;
        //Additionaly if props are present, create a folder for them
        if(drawables.Any(x => x.IsProp)) {
            var genderPropFolderName = sex == SexType.male ? $"{projectName}_male_p.rpf" : $"{projectName}_female_p.rpf";

            var secondLevelPropFolder = Path.Combine(_buildPath, "stream", genderPropFolderName);
            thirdLevelPropFolder = Path.Combine(_buildPath, "stream", genderPropFolderName, $"{pedName}_p_{projectName}");
            
            directoriesToEnsure.Add(secondLevelPropFolder);
            directoriesToEnsure.Add(thirdLevelPropFolder);
        }

        foreach(var dir in directoriesToEnsure) {
            Directory.CreateDirectory(dir);
        }

        var yddPathsDict = await BatchResaveYdd(drawables, maxParallelism: 4, progress: _progress);

        var fileOperations = new List<Task>();

        foreach(var group in drawableGroups) {
            var ymtPath = Path.Combine(secondLevelFolder, $"{pedName}_{projectName}.ymt");
            fileOperations.Add(File.WriteAllBytesAsync(ymtPath, ymtBytes));

            foreach(var d in group) {
                var folderPath = d.IsProp ? thirdLevelPropFolder : thirdLevelFolder;

                var tempYddPath = yddPathsDict[d];
                fileOperations.Add(FileHelper.CopyAsync(tempYddPath, Path.Combine(folderPath, $"{d.Name}{Path.GetExtension(d.FullFilePath)}")));

                foreach(var t in d.Textures)
                {
                    var buildName = RemoveInvalidChars(t.GetBuildName());
                    var finalTexPath = Path.Combine(folderPath, $"{buildName}{Path.GetExtension(t.FullFilePath)}");

                    if (t.IsOptimizedDuringBuild)
                    {
                        var optimizedBytes = await ImgHelper.Optimize(t);
                        if (optimizedBytes == null)
                        {
                            LogHelper.Log($"Skipping corrupted texture: {t.DisplayName}", LogType.Warning);
                            continue;
                        }
                        fileOperations.Add(File.WriteAllBytesAsync(finalTexPath, optimizedBytes));
                    } 
                    else
                    {
                        fileOperations.Add(FileHelper.CopyAsync(t.FullFilePath, finalTexPath));
                    }
                }
            }
        }

        int completedTasks = 0;
        int lastReportedProgress = 0;

        var runningTasks = fileOperations.ToList(); // Start all file operations
        int totalTasks = runningTasks.Count;

        while (completedTasks < totalTasks)
        {
            Task finishedTask = await Task.WhenAny(runningTasks);
            completedTasks++;

            if (completedTasks - lastReportedProgress >= 20 || runningTasks.Count == 0)
            {
                _progress.Report(completedTasks - lastReportedProgress);
                lastReportedProgress = completedTasks;
            }
        }

        await Task.Run(() => {
            var generated = GenerateCreatureMetadata(drawables);
            if (generated != null)
            {
                string creatureMetadataFolder = Path.Combine(firstLevelFolder, "creaturemetadata.rpf");
                Directory.CreateDirectory(creatureMetadataFolder);
                generated.Save(Path.Combine(creatureMetadataFolder, $"mp_creaturemetadata_{GetGenderLetter(sex)}_{projectName}.ymt"));
            }
        });
    }

    private void BuildAltVTomls(List<string> metaFiles)
    {
        StringBuilder resourceTomlBuilder = new();
        resourceTomlBuilder.AppendLine("# This resource was generated by grzyClothTool :)");
        resourceTomlBuilder.AppendLine($"# {GlobalConstants.DISCORD_INVITE_URL}");
        resourceTomlBuilder.AppendLine();
        resourceTomlBuilder.AppendLine("type = 'dlc'");
        resourceTomlBuilder.AppendLine("main = 'stream.toml'");
        resourceTomlBuilder.AppendLine("client-files = [ 'stream/*' ]");

        var finalResourceTomlPath = Path.Combine(_buildPath, "resource.toml");
        File.WriteAllText(finalResourceTomlPath, resourceTomlBuilder.ToString());

        StringBuilder streamTomlBuilder = new();
        streamTomlBuilder.AppendLine("# This resource was generated by grzyClothTool :)");
        streamTomlBuilder.AppendLine($"# {GlobalConstants.DISCORD_INVITE_URL}");
        streamTomlBuilder.AppendLine();
        streamTomlBuilder.AppendLine("files = [");
        streamTomlBuilder.AppendLine("'stream/*',");
        streamTomlBuilder.AppendLine("]");
        streamTomlBuilder.AppendLine();
        streamTomlBuilder.AppendLine("[meta]");

        foreach(var file in metaFiles) {
            streamTomlBuilder.AppendLine($"'stream/{file}' = 'SHOP_PED_APPAREL_META_FILE'");
        }

        var finalStreamTomlPath = Path.Combine(_buildPath, "stream.toml");
        File.WriteAllText(finalStreamTomlPath, streamTomlBuilder.ToString());
    }

    #endregion


    #region Singleplayer

    public async Task BuildSingleplayerResource()
    {
        string dlcRpfPath = Path.Combine(_buildPath, "dlc.rpf");
        if (File.Exists(dlcRpfPath))
        {
            try
            {
                File.Delete(dlcRpfPath);
            }
            catch (Exception ex)
            {
                LogHelper.Log($"Failed to delete existing dlc.rpf: {ex.Message}", LogType.Warning);
            }
        }

        var dlcRpf = RpfFile.CreateNew(_buildPath, "dlc.rpf", RpfEncryption.OPEN);
        BuildSetupXml(dlcRpf.Root);

        var x64 = RpfFile.CreateDirectory(dlcRpf.Root, "x64");
        var common = RpfFile.CreateDirectory(dlcRpf.Root, "common");
        var dataFolder = RpfFile.CreateDirectory(common, "data");

        var models = RpfFile.CreateDirectory(x64, "models");
        var cdimages = RpfFile.CreateDirectory(models, "cdimages");

        // Track all created RPF names per gender to generate content.xml after building
        var maleRpfNames = new List<string>();
        var femaleRpfNames = new List<string>();

        int counter = 1;
        
        foreach (var selectedAddon in MainWindow.AddonManager.Addons)
        {
            SetAddon(selectedAddon);
            SetNumber(counter);

            if (selectedAddon.HasSex(SexType.male))
            {
                var bytes = BuildYMT(SexType.male);
                var (name, metaBytes) = BuildMeta(SexType.male);
                RpfFile.CreateFile(dataFolder, name, metaBytes);
                var rpfNames = await BuildSingleplayerFilesAsync(SexType.male, bytes, counter, cdimages);
                maleRpfNames.AddRange(rpfNames);
            }

            if (selectedAddon.HasSex(SexType.female))
            {
                var bytes = BuildYMT(SexType.female);
                var (name, metaBytes) = BuildMeta(SexType.female);
                RpfFile.CreateFile(dataFolder, name, metaBytes);
                var rpfNames = await BuildSingleplayerFilesAsync(SexType.female, bytes, counter, cdimages);
                femaleRpfNames.AddRange(rpfNames);
            }

            counter++;
        }

        // Build content.xml AFTER all RPFs are created so we know about any splits
        var creatureMetadatas = BuildContentXml(dlcRpf.Root, maleRpfNames, femaleRpfNames);

        if (creatureMetadatas.Count > 0)
        {
            var animFolder = RpfFile.CreateDirectory(x64, "anim");
            var creature = RpfFile.CreateNew(animFolder, "creaturemetadata.rpf");

            foreach (var meta in creatureMetadatas)
            {
                RpfFile.CreateFile(creature.Root, meta.SingleplayerFileName + ".ymt", meta.Save());
            }
        }

        CleanupBuildTempDirectory();
    }

    private List<RbfFile> BuildContentXml(RpfDirectoryEntry dir, List<string> maleRpfNames, List<string> femaleRpfNames)
    {
        StringBuilder sb = new();

        sb.AppendLine($"<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine($"<CDataFileMgr__ContentsOfDataFileXml>");
        sb.AppendLine($"  <disabledFiles />");
        sb.AppendLine($"  <includedXmlFiles />");
        sb.AppendLine($"  <includedDataFiles />");
        sb.AppendLine($"  <dataFiles>");

        var generatedCreatureMetadatas = new List<RbfFile>();
        var filesToEnable = new List<string>();
        foreach (var addon in MainWindow.AddonManager.Addons)
        {
            if (addon.HasSex(SexType.male))
            {
                sb.AppendLine($"    <Item>");
                sb.AppendLine($"      <filename>dlc_{_projectName}:/common/data/mp_m_freemode_01_{_projectName}.meta</filename>");
                sb.AppendLine($"      <fileType>SHOP_PED_APPAREL_META_FILE</fileType>");
                sb.AppendLine($"      <overlay value=\"false\" />");
                sb.AppendLine($"      <disabled value=\"true\" />");
                sb.AppendLine($"      <persistent value=\"false\" />");
                sb.AppendLine($"    </Item>");

                filesToEnable.Add($"dlc_{_projectName}:/common/data/mp_m_freemode_01_{_projectName}.meta");

                // Reference all male RPFs (including splits)
                foreach (var rpfName in maleRpfNames)
                {
                    sb.AppendLine($"    <Item>");
                    sb.AppendLine($"      <filename>dlc_{_projectName}:/%PLATFORM%/models/cdimages/{rpfName}</filename>");
                    sb.AppendLine($"      <fileType>RPF_FILE</fileType>");
                    sb.AppendLine($"      <overlay value=\"false\" />");
                    sb.AppendLine($"      <disabled value=\"true\" />");
                    sb.AppendLine($"      <persistent value=\"true\" />");
                    sb.AppendLine($"    </Item>");

                    filesToEnable.Add($"dlc_{_projectName}:/%PLATFORM%/models/cdimages/{rpfName}");
                }

                if (addon.HasProps())
                {
                    sb.AppendLine($"    <Item>");
                    sb.AppendLine($"      <filename>dlc_{_projectName}:/%PLATFORM%/models/cdimages/{_projectName}_male_p.rpf</filename>");
                    sb.AppendLine($"      <fileType>RPF_FILE</fileType>");
                    sb.AppendLine($"      <overlay value=\"false\" />");
                    sb.AppendLine($"      <disabled value=\"true\" />");
                    sb.AppendLine($"      <persistent value=\"true\" />");
                    sb.AppendLine($"    </Item>");

                    filesToEnable.Add($"dlc_{_projectName}:/%PLATFORM%/models/cdimages/{_projectName}_male_p.rpf");
                }

                var drawables = addon.Drawables.Where(x => x.Sex == SexType.male).ToList();
                var generated = GenerateCreatureMetadata(drawables);
                if (generated != null)
                {
                    generated.SingleplayerFileName = $"mp_creaturemetadata_m_{_projectName}";
                    generatedCreatureMetadatas.Add(generated);
                }
            }

            if (addon.HasSex(SexType.female))
            {
                sb.AppendLine($"    <Item>");
                sb.AppendLine($"      <filename>dlc_{_projectName}:/common/data/mp_f_freemode_01_{_projectName}.meta</filename>");
                sb.AppendLine($"      <fileType>SHOP_PED_APPAREL_META_FILE</fileType>");
                sb.AppendLine($"      <overlay value=\"false\" />");
                sb.AppendLine($"      <disabled value=\"true\" />");
                sb.AppendLine($"      <persistent value=\"false\" />");
                sb.AppendLine($"    </Item>");

                filesToEnable.Add($"dlc_{_projectName}:/common/data/mp_f_freemode_01_{_projectName}.meta");

                // Reference all female RPFs (including splits)
                foreach (var rpfName in femaleRpfNames)
                {
                    sb.AppendLine($"    <Item>");
                    sb.AppendLine($"      <filename>dlc_{_projectName}:/%PLATFORM%/models/cdimages/{rpfName}</filename>");
                    sb.AppendLine($"      <fileType>RPF_FILE</fileType>");
                    sb.AppendLine($"      <overlay value=\"false\" />");
                    sb.AppendLine($"      <disabled value=\"true\" />");
                    sb.AppendLine($"      <persistent value=\"true\" />");
                    sb.AppendLine($"    </Item>");

                    filesToEnable.Add($"dlc_{_projectName}:/%PLATFORM%/models/cdimages/{rpfName}");
                }

                if (addon.HasProps())
                {
                    sb.AppendLine($"    <Item>");
                    sb.AppendLine($"      <filename>dlc_{_projectName}:/%PLATFORM%/models/cdimages/{_projectName}_female_p.rpf</filename>");
                    sb.AppendLine($"      <fileType>RPF_FILE</fileType>");
                    sb.AppendLine($"      <overlay value=\"false\" />");
                    sb.AppendLine($"      <disabled value=\"true\" />");
                    sb.AppendLine($"      <persistent value=\"true\" />");
                    sb.AppendLine($"    </Item>");

                    filesToEnable.Add($"dlc_{_projectName}:/%PLATFORM%/models/cdimages/{_projectName}_female_p.rpf");
                }

                var drawables = addon.Drawables.Where(x => x.Sex == SexType.female).ToList();
                var generated = GenerateCreatureMetadata(drawables);
                if (generated != null)
                {
                    generated.SingleplayerFileName = $"mp_creaturemetadata_f_{_projectName}";
                    generatedCreatureMetadatas.Add(generated);
                }
            }
        }

        if (generatedCreatureMetadatas.Count > 0)
        {
            sb.AppendLine($"    <Item>");
            sb.AppendLine($"      <filename>dlc_{_projectName}:/%PLATFORM%/anim/creaturemetadata.rpf</filename>");
            sb.AppendLine($"      <fileType>RPF_FILE</fileType>");
            sb.AppendLine($"      <overlay value=\"false\" />");
            sb.AppendLine($"      <disabled value=\"true\" />");
            sb.AppendLine($"      <persistent value=\"true\" />");
            sb.AppendLine($"    </Item>");

            filesToEnable.Add($"dlc_{_projectName}:/%PLATFORM%/anim/creaturemetadata.rpf");
        }

        sb.AppendLine($"  </dataFiles>");
        sb.AppendLine($"  <contentChangeSets>");
        sb.AppendLine($"    <Item>");
        sb.AppendLine($"      <changeSetName>{_projectName.ToUpper()}_GEN</changeSetName>");
        sb.AppendLine($"      <mapChangeSetData />");
        sb.AppendLine($"      <filesToInvalidate />");
        sb.AppendLine($"      <filesToDisable />");
        sb.AppendLine($"	  <filesToEnable>");

        foreach (var file in filesToEnable)
        {
            sb.AppendLine($"	    <Item>{file}</Item>");
        }

        sb.AppendLine($"	  </filesToEnable>");
        sb.AppendLine($"      <txdToLoad />");
        sb.AppendLine($"      <txdToUnload />");
        sb.AppendLine($"      <residentResources />");
        sb.AppendLine($"      <unregisterResources />");
        sb.AppendLine($"      <requiresLoadingScreen value=\"false\" />");
        sb.AppendLine($"    </Item>");
        sb.AppendLine($"  </contentChangeSets>");
        sb.AppendLine($"  <patchFiles />");
        sb.AppendLine($"</CDataFileMgr__ContentsOfDataFileXml>");

        RpfFile.CreateFile(dir, "content.xml", Encoding.UTF8.GetBytes(sb.ToString()));

        return generatedCreatureMetadatas;
    }

    private void BuildSetupXml(RpfDirectoryEntry dir)
    {
        var timestamp = DateTimeOffset.UtcNow.ToString("dd/MM/yyyy HH:mm:ss");

        StringBuilder sb = new();
        sb.AppendLine($"<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine($"<SSetupData>");
        sb.AppendLine($"  <deviceName>dlc_{_projectName}</deviceName>");
        sb.AppendLine($"  <datFile>content.xml</datFile>");
        sb.AppendLine($"  <timeStamp>{timestamp}</timeStamp>");
        sb.AppendLine($"  <nameHash>{_projectName}</nameHash>");
        sb.AppendLine($"  <contentChangeSets />");
        sb.AppendLine($"  <contentChangeSetGroups>");
        sb.AppendLine($"    <Item>");
        sb.AppendLine($"      <NameHash>GROUP_STARTUP</NameHash>");
        sb.AppendLine($"      <ContentChangeSets>");
        sb.AppendLine($"        <Item>{_projectName.ToUpper()}_GEN</Item>");
        sb.AppendLine($"      </ContentChangeSets>");
        sb.AppendLine($"    </Item>");
        sb.AppendLine($"  </contentChangeSetGroups>");
        sb.AppendLine($"  <startupScript />");
        sb.AppendLine($"  <scriptCallstackSize value=\"0\" />");
        sb.AppendLine($"  <type>EXTRACONTENT_COMPAT_PACK</type>");
        sb.AppendLine($"  <order value=\"999\" />");
        sb.AppendLine($"  <minorOrder value=\"0\" />");
        sb.AppendLine($"  <isLevelPack value=\"false\" />");
        sb.AppendLine($"  <dependencyPackHash />");
        sb.AppendLine($"  <requiredVersion />");
        sb.AppendLine($"  <subPackCount value=\"0\" />");
        sb.AppendLine($"</SSetupData>");

        RpfFile.CreateFile(dir, "setup2.xml", Encoding.UTF8.GetBytes(sb.ToString()));
    }

    // Maximum names data size before splitting into a new RPF.
    // RPF7 format stores NameOffset as uint16 (max 65535).
    // We use 60000 as threshold to leave safety margin for directory entry names, etc.
    private const int RPF_NAMES_SPLIT_THRESHOLD = 60000;

    private async Task<List<string>> BuildSingleplayerFilesAsync(SexType sex, byte[] ymtBytes, int counter, RpfDirectoryEntry cdimages)
    {
        var pedName = GetPedName(sex);
        var projectName = GetProjectName(counter);

        var drawables = _addon.Drawables.Where(x => x.Sex == sex).ToList();
        var drawableGroups = drawables.Select((x, i) => new { Index = i, Value = x })
                                       .GroupBy(x => x.Value.Number / GlobalConstants.MAX_DRAWABLES_IN_ADDON)
                                       .Select(x => x.Select(v => v.Value).ToList())
                                       .ToList();

        var yddPathsDict = await BatchResaveYdd(drawables, maxParallelism: 4, progress: _progress);

        var genderRpfName = sex == SexType.male ? "_male" : "_female";
        var internalFolderName = pedName + "_" + projectName;

        // Track cumulative unique names size for the current RPF
        var currentNamesSize = 0;
        var knownNames = new HashSet<string>();
        var rpfIndex = 1;
        var createdRpfNames = new List<string>();

        // Helper to estimate name contribution (name bytes + null terminator)
        int EstimateNameSize(string name)
        {
            if (knownNames.Contains(name)) return 0;
            return System.Text.Encoding.UTF8.GetByteCount(name) + 1; // +1 for null terminator
        }

        void TrackName(string name)
        {
            if (knownNames.Add(name))
            {
                currentNamesSize += System.Text.Encoding.UTF8.GetByteCount(name) + 1;
            }
        }

        // Create initial RPF
        string GetRpfFileName(int index)
        {
            if (index == 1) return projectName + genderRpfName + ".rpf";
            return projectName + genderRpfName + "_" + index + ".rpf";
        }

        var currentRpfFileName = GetRpfFileName(rpfIndex);
        var componentsRpf = RpfFile.CreateNew(cdimages, currentRpfFileName);
        var componentsFolder = RpfFile.CreateDirectory(componentsRpf.Root, internalFolderName);
        createdRpfNames.Add(currentRpfFileName);

        // Track root + directory names
        TrackName(""); // root entry
        TrackName(internalFolderName);

        RpfFile propsRpf = null;
        RpfDirectoryEntry propsFolder = null;
        if (_addon.HasProps())
        {
            propsRpf = RpfFile.CreateNew(cdimages, projectName + genderRpfName + "_p" + ".rpf");
            propsFolder = RpfFile.CreateDirectory(propsRpf.Root, pedName + "_p_" + projectName);
        }

        // YMT goes into the first RPF only
        var ymtName = $"{pedName}_{projectName}.ymt";
        TrackName(ymtName);
        RpfFile.CreateFile(componentsRpf.Root, ymtName, ymtBytes);

        foreach (var group in drawableGroups)
        {
            foreach (var d in group)
            {
                // Props go to their own RPF, skip split logic for them
                if (d.IsProp)
                {
                    var tempYddPath = yddPathsDict[d];
                    var drawableBytes = File.ReadAllBytes(tempYddPath);
                    RpfFile.CreateFile(propsFolder, $"{d.Name}{Path.GetExtension(d.FullFilePath)}", drawableBytes);

                    foreach (var t in d.Textures)
                    {
                        var displayName = RemoveInvalidChars(t.GetBuildName());
                        if (t.IsOptimizedDuringBuild)
                        {
                            var optimizedBytes = await ImgHelper.Optimize(t);
                            if (optimizedBytes == null)
                            {
                                LogHelper.Log($"Skipping corrupted texture: {t.DisplayName}", LogType.Warning);
                                _progress?.Report(1);
                                continue;
                            }
                            RpfFile.CreateFile(propsFolder, $"{displayName}{Path.GetExtension(t.FullFilePath)}", optimizedBytes);
                        }
                        else
                        {
                            var texBytes = File.ReadAllBytes(t.FullFilePath);
                            RpfFile.CreateFile(propsFolder, $"{displayName}{Path.GetExtension(t.FullFilePath)}", texBytes);
                        }
                        _progress?.Report(1);
                    }
                    continue;
                }

                // Estimate names size for this drawable + all its textures
                var drawableFileName = $"{d.Name}{Path.GetExtension(d.FullFilePath)}";
                var estimatedAddition = EstimateNameSize(drawableFileName);
                foreach (var t in d.Textures)
                {
                    var texDisplayName = RemoveInvalidChars(t.GetBuildName());
                    var texFileName = $"{texDisplayName}{Path.GetExtension(t.FullFilePath)}";
                    estimatedAddition += EstimateNameSize(texFileName);
                }

                // Check if adding this drawable would exceed the threshold
                if (currentNamesSize + estimatedAddition > RPF_NAMES_SPLIT_THRESHOLD && currentNamesSize > 0)
                {
                    // Create a new split RPF
                    rpfIndex++;
                    currentRpfFileName = GetRpfFileName(rpfIndex);
                    componentsRpf = RpfFile.CreateNew(cdimages, currentRpfFileName);
                    componentsFolder = RpfFile.CreateDirectory(componentsRpf.Root, internalFolderName);
                    createdRpfNames.Add(currentRpfFileName);

                    // Reset tracking for the new RPF
                    currentNamesSize = 0;
                    knownNames.Clear();
                    TrackName(""); // root
                    TrackName(internalFolderName);

                    LogHelper.Log($"RPF names limit approaching, created split archive: {currentRpfFileName}", LogType.Info);
                }

                // Add the drawable file
                var tempPath = yddPathsDict[d];
                var dBytes = File.ReadAllBytes(tempPath);
                TrackName(drawableFileName);
                RpfFile.CreateFile(componentsFolder, drawableFileName, dBytes);

                // Add all textures for this drawable
                foreach (var t in d.Textures)
                {
                    var displayName = RemoveInvalidChars(t.GetBuildName());
                    var texFileName = $"{displayName}{Path.GetExtension(t.FullFilePath)}";
                    TrackName(texFileName);

                    if (t.IsOptimizedDuringBuild)
                    {
                        var optimizedBytes = await ImgHelper.Optimize(t);
                        if (optimizedBytes == null)
                        {
                            LogHelper.Log($"Skipping corrupted texture: {t.DisplayName}", LogType.Warning);
                            _progress?.Report(1);
                            continue;
                        }
                        RpfFile.CreateFile(componentsFolder, texFileName, optimizedBytes);
                    }
                    else
                    {
                        var texBytes = File.ReadAllBytes(t.FullFilePath);
                        RpfFile.CreateFile(componentsFolder, texFileName, texBytes);
                    }

                    _progress?.Report(1);
                }
            }
        }

        return createdRpfNames;
    }


    #endregion


    #region Generic

    private void AddBuildTasksForSex(Addon selectedAddon, SexType sexType, List<Task> tasks, List<string> metaFiles, int counter, RpfDirectoryEntry cdimages = null, RpfDirectoryEntry dataFolder = null)
    {
        // check the current build chunk, not the whole addon - a chunk may contain only one sex
        if (_buildDrawables.Any(x => x.Sex == sexType))
        {
            var bytes = BuildYMT(sexType);
            if (_buildResourceType == BuildResourceType.FiveM)
            {
                tasks.Add(BuildFiveMFilesAsync(sexType, bytes, counter));
            }
            else if (_buildResourceType == BuildResourceType.AltV)
            {
                tasks.Add(BuildAltVFilesAsync(sexType, bytes, counter));
            }
            else if (_buildResourceType == BuildResourceType.Singleplayer)
            {
                var (name, metaBytes) = BuildMeta(sexType);
                RpfFile.CreateFile(dataFolder, name, metaBytes);
                tasks.Add(BuildSingleplayerFilesAsync(sexType, bytes, counter, cdimages));
            }

            if (_buildResourceType != BuildResourceType.Singleplayer)
            {
                var (metaName, metaContent) = BuildMeta(sexType);
                metaFiles.Add(metaName);

                var path = _buildResourceType == BuildResourceType.FiveM ? Path.Combine(_buildPath, metaName) : Path.Combine(_buildPath, "stream", metaName);
                tasks.Add(File.WriteAllBytesAsync(path, metaContent));
            }
        }
    }

    private byte[] BuildYMT(SexType sex)
    {
        var mb = new MetaBuilder();
        var mdb = mb.EnsureBlock(MetaName.CPedVariationInfo);
        var CPed = new CPedVariationInfo
        {
            bHasDrawblVariations = 1,
            bHasTexVariations = 1,
            bHasLowLODs = 0,
            bIsSuperLOD = 0
        };

        ArrayOfBytes12 availComp = new();
        var generatedAvailComp = Addon.GenerateAvailComp(_buildDrawables);
        availComp.SetBytes(generatedAvailComp);
        CPed.availComp = availComp;

        var allDrawables = _buildDrawables.Where(x => x.Sex == sex).ToList();
        var allCompDrawablesArray = allDrawables.Where(x => !x.IsProp).ToArray();
        var allPropDrawablesArray = allDrawables.Where(x => x.IsProp).ToArray();

        var components = new Dictionary<byte, CPVComponentData>();
        for (byte i = 0; i < generatedAvailComp.Length; i++)
        {
            if (generatedAvailComp[i] == 255) { continue; }

            var drawablesArray = allCompDrawablesArray.Where(x => x.TypeNumeric == i).ToArray();
            var drawables = new CPVDrawblData[drawablesArray.Length];

            for (int d = 0; d < drawables.Length; d++)
            {
                drawables[d].propMask = (byte)(drawablesArray[d].HasSkin ? 17 : 1);
                drawables[d].numAlternatives = (byte)(string.IsNullOrEmpty(drawablesArray[d].FirstPersonPath) ? 0 : 1);
                drawables[d].clothData = new CPVDrawblData__CPVClothComponentData() { ownsCloth = (byte)(string.IsNullOrEmpty(drawablesArray[d].ClothPhysicsPath) ? 0 : 1) };

                var texturesArray = drawablesArray[d].Textures.ToArray();
                var textures = new CPVTextureData[texturesArray.Length];
                for (int t = 0; t < textures.Length; t++)
                {
                    textures[t].texId = (byte)(drawablesArray[d].HasSkin ? 1 : 0);
                    textures[t].distribution = 255; //seems to be always 255
                }
                drawables[d].aTexData = mb.AddItemArrayPtr(MetaName.CPVTextureData, textures);
            };

            components[i] = new CPVComponentData()
            {
                // numAvailTex is an UnsignedByte in the game format, clamp to 255 to avoid silent overflow with 256 drawables
                numAvailTex = (byte)Math.Min(drawablesArray.Sum(y => y.Textures.Count), 255),
                aDrawblData3 = mb.AddItemArrayPtr(MetaName.CPVDrawblData, drawables)
            };
        }

        CPed.aComponentData3 = mb.AddItemArrayPtr(MetaName.CPVComponentData, components.Values.ToArray());

        var compInfos = new CComponentInfo[allCompDrawablesArray.Length];
        for (int i = 0; i < compInfos.Length; i++)
        {
            var drawable = allCompDrawablesArray[i];
            compInfos[i].pedXml_audioID = JenkHash.GenHash(drawable.Audio);
            compInfos[i].pedXml_audioID2 = JenkHash.GenHash("none"); //todo
            compInfos[i].pedXml_expressionMods = new ArrayOfFloats5
            {
                // f0 on hair (comp 2) = hair scale under hats, negative value lowers the hair when any hat prop is worn
                f0 = drawable.TypeNumeric == 2 && drawable.EnableHairScale ? -drawable.HairScaleValue : 0,
                f1 = 0,
                f2 = 0,
                f3 = 0,
                f4 = drawable.EnableHighHeels ? drawable.HighHeelsValue : 0 // f4 on feet (comp 6) = high heels height
            };
            compInfos[i].flags = (uint)drawable.Flags;
            compInfos[i].inclusions = 0;
            compInfos[i].exclusions = 0;
            compInfos[i].pedXml_vfxComps = ePedVarComp.PV_COMP_HEAD;
            compInfos[i].pedXml_flags = 0;
            compInfos[i].pedXml_compIdx = (byte)drawable.TypeNumeric;
            compInfos[i].pedXml_drawblIdx = (byte)(drawable.Number - _chunkOffset);
        }

        CPed.compInfos = mb.AddItemArrayPtr(MetaName.CComponentInfo, compInfos);

        var propInfo = new CPedPropInfo
        {
            numAvailProps = (byte)allPropDrawablesArray.Length
        };

        var props = new CPedPropMetaData[allPropDrawablesArray.Length];
        for (int i = 0; i < props.Length; i++)
        {
            var prop = allPropDrawablesArray[i];
            props[i].audioId = JenkHash.GenHash(prop.Audio);
            props[i].expressionMods = new ArrayOfFloats5 { f0 = prop.EnableHairScale ? -prop.HairScaleValue : 0, f1 = 0, f2 = 0, f3 = 0, f4 = 0 };

            var texturesArray = prop.Textures.ToArray();
            var textures = new CPedPropTexData[texturesArray.Length];
            for (int t = 0; t < textures.Length; t++)
            {
                textures[t].inclusions = 0;
                textures[t].exclusions = 0;
                textures[t].texId = (byte)t;
                textures[t].inclusionId = 0;
                textures[t].exclusionId = 0;
                textures[t].distribution = 255;
            }

            ePropRenderFlags renderFlag = 0;
            if (Enum.TryParse(prop.RenderFlag, out ePropRenderFlags res))
            {
                renderFlag = res;
            }

            props[i].texData = mb.AddItemArrayPtr(MetaName.CPedPropTexData, textures);
            props[i].renderFlags = renderFlag;
            props[i].propFlags = (uint)prop.Flags;
            props[i].flags = 0;
            props[i].anchorId = (byte)prop.TypeNumeric;
            props[i].propId = (byte)(prop.Number - _chunkOffset);
            props[i].Unk_2894625425 = 0;
        }
        propInfo.aPropMetaData = mb.AddItemArrayPtr(MetaName.CPedPropMetaData, props);

        var uniqueProps = allPropDrawablesArray.GroupBy(x => x.TypeNumeric).Select(g => g.First()).ToArray();
        var anchors = new CAnchorProps[uniqueProps.Length];
        for (int i = 0; i < anchors.Length; i++)
        {
            var propsOfType = allPropDrawablesArray.Where(x => x.TypeNumeric == uniqueProps[i].TypeNumeric);
            List<byte> items = propsOfType.Select(p => (byte)p.Textures.Count).ToList();

            anchors[i].props = mb.AddByteArrayPtr([.. items]);
            anchors[i].anchor = ((eAnchorPoints)propsOfType.First().TypeNumeric);
        }
        propInfo.aAnchors = mb.AddItemArrayPtr(MetaName.CAnchorProps, anchors);

        CPed.propInfo = propInfo;
        var projectName = GetProjectName();
        CPed.dlcName = JenkHash.GenHash(projectName);

        mb.AddItem(MetaName.CPedVariationInfo, CPed);

        mb.AddStructureInfo(MetaName.CPedVariationInfo);
        mb.AddStructureInfo(MetaName.CPedPropInfo);
        mb.AddStructureInfo(MetaName.CPedPropTexData);
        mb.AddStructureInfo(MetaName.CAnchorProps);
        mb.AddStructureInfo(MetaName.CComponentInfo);
        mb.AddStructureInfo(MetaName.CPVComponentData);
        mb.AddStructureInfo(MetaName.CPVDrawblData);
        mb.AddStructureInfo(MetaName.CPVDrawblData__CPVClothComponentData);
        mb.AddStructureInfo(MetaName.CPVTextureData);
        mb.AddStructureInfo(MetaName.CPedPropMetaData);
        mb.AddEnumInfo(MetaName.ePedVarComp);
        mb.AddEnumInfo(MetaName.eAnchorPoints);
        mb.AddEnumInfo(MetaName.ePropRenderFlags);

        Meta meta = mb.GetMeta();
        meta.Name = projectName;

        byte[] data = ResourceBuilder.Build(meta, 2);

        return data;
    }

    private (string, byte[]) BuildMeta(SexType sex)
    {
        var eCharacter = sex == SexType.male ? "SCR_CHAR_MULTIPLAYER" : "SCR_CHAR_MULTIPLAYER_F";
        var genderLetter = GetGenderLetter(sex);
        var pedName = GetPedName(sex);
        var projectName = GetProjectName();

        StringBuilder sb = new();
        sb.AppendLine(MetaXmlBase.XmlHeader);

        MetaXmlBase.OpenTag(sb, 0, "ShopPedApparel");
        MetaXmlBase.StringTag(sb, 4, "pedName", pedName);
        MetaXmlBase.StringTag(sb, 4, "dlcName", projectName);
        MetaXmlBase.StringTag(sb, 4, "fullDlcName", pedName + "_" + projectName);
        MetaXmlBase.StringTag(sb, 4, "eCharacter", eCharacter);
        MetaXmlBase.StringTag(sb, 4, "creatureMetaData", "mp_creaturemetadata_" + genderLetter + "_" + projectName);

        MetaXmlBase.OpenTag(sb, 4, "pedOutfits");
        MetaXmlBase.CloseTag(sb, 4, "pedOutfits");
        MetaXmlBase.OpenTag(sb, 4, "pedComponents");
        MetaXmlBase.CloseTag(sb, 4, "pedComponents");
        MetaXmlBase.OpenTag(sb, 4, "pedProps");
        MetaXmlBase.CloseTag(sb, 4, "pedProps");

        MetaXmlBase.CloseTag(sb, 0, "ShopPedApparel");

        var xml = sb.ToString();


        var name = pedName + "_" + projectName + ".meta";

        var bytes = Encoding.UTF8.GetBytes(xml);
        return (name, bytes);
    }

    private void BuildFirstPersonAlternatesMeta()
    {
        if (firstPersonFiles.Count > 0)
        {

            StringBuilder sb = new();
            sb.AppendLine(MetaXmlBase.XmlHeader);

            MetaXmlBase.OpenTag(sb, 0, "FirstPersonAlternateData");
            MetaXmlBase.OpenTag(sb, 4, "alternates");

            foreach (var file in firstPersonFiles)
            {
                MetaXmlBase.OpenTag(sb, 8, "Item");
                MetaXmlBase.StringTag(sb, 12, "assetName", file);
                MetaXmlBase.ValueTag(sb, 12, "alternate", "1");
                MetaXmlBase.CloseTag(sb, 8, "Item");
            }

            MetaXmlBase.CloseTag(sb, 4, "alternates");
            MetaXmlBase.CloseTag(sb, 0, "FirstPersonAlternateData");

            var finalPath = Path.Combine(_buildPath, $"first_person_alternates_{_projectName}.meta");
            File.WriteAllText(finalPath, sb.ToString());
        }
    }

    private void BuildPedAlternativeVariationsMeta()
    {
        var projectName = GetProjectName();
        var pedAlternativeVariations = new PedAlternativeVariations();

        foreach (var sex in new[] { SexType.male, SexType.female })
        {

            var addonMasksHideHair = _buildDrawables
                .Where(x => x.Sex == sex && x.TypeNumeric == 1 && !x.IsProp && x.HidesHair)
                .ToList();

            var addonHairs = _buildDrawables
                .Where(x => x.Sex == sex && x.TypeNumeric == 2 && !x.IsProp)
                .ToList();

            if (addonMasksHideHair.Count == 0 && addonHairs.Count == 0)
            {
                continue;
            }

            var pedName = sex == SexType.male ? "mp_m_freemode_01" : "mp_f_freemode_01";
            var ped = new PedVariation { Name = pedName };

            if (addonMasksHideHair.Count != 0)
            {
                var hairEntries = PedAlternativeVariationsHelper.GetHairEntriesForSex(sex);

                foreach (var hairEntry in hairEntries)
                {
                    foreach (var hairIndex in hairEntry.Indices)
                    {
                        ped.Switches.Add(new AlternateSwitch
                        {
                            DlcNameHash = string.IsNullOrEmpty(hairEntry.DlcNameHash) ? null : hairEntry.DlcNameHash,
                            Component = 2,
                            Index = hairIndex,
                            Alt = 1,
                            SourceAssets = [.. addonMasksHideHair.Select(mask => new SourceAsset
                            {
                                DlcNameHash = projectName,
                                Component = 1,
                                Index = mask.Number - _chunkOffset
                            })]
                        });
                    }
                }

                foreach (var hair in addonHairs)
                {
                    ped.Switches.Add(new AlternateSwitch
                    {
                        DlcNameHash = projectName,
                        Component = 2,
                        Index = hair.Number - _chunkOffset,
                        Alt = 1,
                        SourceAssets = [.. addonMasksHideHair.Select(mask => new SourceAsset
                        {
                            DlcNameHash = projectName,
                            Component = 1,
                            Index = mask.Number - _chunkOffset
                        })]
                    });
                }
            }

            if (addonHairs.Count != 0)
            {
                var maskEntries = PedAlternativeVariationsHelper.GetMaskEntriesForSex(sex);

                foreach (var hair in addonHairs)
                {
                    var sourceAssets = new List<SourceAsset>();
                    
                    foreach (var maskEntry in maskEntries)
                    {
                        sourceAssets.AddRange(maskEntry.Indices.Select(maskIndex => new SourceAsset
                        {
                            DlcNameHash = maskEntry.DlcNameHash,
                            Component = 1,
                            Index = maskIndex
                        }));
                    }

                    ped.Switches.Add(new AlternateSwitch
                    {
                        DlcNameHash = projectName,
                        Component = 2,
                        Index = hair.Number - _chunkOffset,
                        Alt = 1,
                        SourceAssets = sourceAssets
                    });
                }
            }

            pedAlternativeVariations.Peds.Add(ped);
        }

        if (pedAlternativeVariations.Peds.Count == 0)
        {
            return;
        }

        var xmlDoc = pedAlternativeVariations.ToXml();
        var finalPath = Path.Combine(_buildPath, $"pedalternativevariations_{projectName}.meta");
        xmlDoc.Save(finalPath);
    }

    private static RbfFile GenerateCreatureMetadata(List<GDrawable> drawables, int chunkOffset = 0)
    {
        //taken from ymteditor because it works fine xd
        var shouldGenCreatureHeels = drawables.Any(x => x.EnableHighHeels);
        var shouldGenCreatureHats = drawables.Any(x => x.IsProp && x.EnableHairScale);
        var shouldGenCreatureHairs = drawables.Any(x => x.TypeNumeric == 2 && x.IsComponent && x.EnableHairScale);
        if (!shouldGenCreatureHeels && !shouldGenCreatureHats && !shouldGenCreatureHairs) return null;

        XElement xml = new("CCreatureMetaData");
        XElement pedCompExpressions = new("pedCompExpressions");
        if (shouldGenCreatureHeels)
        {
            var feetDrawables = drawables.Where(x => x.TypeNumeric == 6 && x.IsComponent);
            foreach (var comp in feetDrawables)
            {
                XElement pedCompItem = new("Item");
                pedCompItem.Add(new XElement("pedCompID", new XAttribute("value", string.Format("0x{0:X}", 6))));
                pedCompItem.Add(new XElement("pedCompVarIndex", new XAttribute("value", string.Format("0x{0:X}", comp.Number - chunkOffset))));
                pedCompItem.Add(new XElement("pedCompExpressionIndex", new XAttribute("value", string.Format("0x{0:X}", 4))));
                pedCompItem.Add(new XElement("tracks", new XAttribute("content", "char_array"), 33));
                pedCompItem.Add(new XElement("ids", new XAttribute("content", "short_array"), 28462));
                pedCompItem.Add(new XElement("types", new XAttribute("content", "char_array"), 2));
                pedCompItem.Add(new XElement("components", new XAttribute("content", "char_array"), 1));
                pedCompExpressions.Add(pedCompItem);
            }
        }

        if (shouldGenCreatureHairs)
        {
            // hair scale under hats - same "hat" track (13201) as prop expressions, expression index 0 maps to expressionMods f0 in the ymt
            var hairDrawables = drawables.Where(x => x.TypeNumeric == 2 && x.IsComponent);
            foreach (var comp in hairDrawables)
            {
                XElement pedCompItem = new("Item");
                pedCompItem.Add(new XElement("pedCompID", new XAttribute("value", string.Format("0x{0:X}", 2))));
                pedCompItem.Add(new XElement("pedCompVarIndex", new XAttribute("value", string.Format("0x{0:X}", comp.Number - chunkOffset))));
                pedCompItem.Add(new XElement("pedCompExpressionIndex", new XAttribute("value", string.Format("0x{0:X}", 0))));
                pedCompItem.Add(new XElement("tracks", new XAttribute("content", "char_array"), 33));
                pedCompItem.Add(new XElement("ids", new XAttribute("content", "short_array"), 13201));
                pedCompItem.Add(new XElement("types", new XAttribute("content", "char_array"), 2));
                pedCompItem.Add(new XElement("components", new XAttribute("content", "char_array"), 1));
                pedCompExpressions.Add(pedCompItem);
            }
        }
        xml.Add(pedCompExpressions);

        XElement pedPropExpressions = new("pedPropExpressions");
        if (shouldGenCreatureHats)
        {
            //all original GTA have that one first entry, without it, fivem was sometimes crashing(?)
            XElement FirstpedPropItem = new("Item");
            FirstpedPropItem.Add(new XElement("pedPropID", new XAttribute("value", string.Format("0x{0:X}", 0))));
            FirstpedPropItem.Add(new XElement("pedPropVarIndex", new XAttribute("value", string.Format("0x{0:X}", -1))));
            FirstpedPropItem.Add(new XElement("pedPropExpressionIndex", new XAttribute("value", string.Format("0x{0:X}", -1))));
            FirstpedPropItem.Add(new XElement("tracks", new XAttribute("content", "char_array"), 33));
            FirstpedPropItem.Add(new XElement("ids", new XAttribute("content", "short_array"), 13201));
            FirstpedPropItem.Add(new XElement("types", new XAttribute("content", "char_array"), 2));
            FirstpedPropItem.Add(new XElement("components", new XAttribute("content", "char_array"), 1));
            pedPropExpressions.Add(FirstpedPropItem);

            foreach (var prop in drawables.Where(x => x.TypeNumeric == 0 && x.IsProp))
            {
                XElement pedPropItem = new("Item");
                pedPropItem.Add(new XElement("pedPropID", new XAttribute("value", string.Format("0x{0:X}", 0))));
                pedPropItem.Add(new XElement("pedPropVarIndex", new XAttribute("value", string.Format("0x{0:X}", prop.Number - chunkOffset))));
                pedPropItem.Add(new XElement("pedPropExpressionIndex", new XAttribute("value", string.Format("0x{0:X}", 0))));
                pedPropItem.Add(new XElement("tracks", new XAttribute("content", "char_array"), 33));
                pedPropItem.Add(new XElement("ids", new XAttribute("content", "short_array"), 13201));
                pedPropItem.Add(new XElement("types", new XAttribute("content", "char_array"), 2));
                pedPropItem.Add(new XElement("components", new XAttribute("content", "char_array"), 1));
                pedPropExpressions.Add(pedPropItem);
            }
        }
        xml.Add(pedPropExpressions);

        //create XmlDocument from XElement
        var xmldoc = new XmlDocument();
        xmldoc.Load(xml.CreateReader());

        RbfFile rbf = XmlRbf.GetRbf(xmldoc);
        return rbf;
    }

    /// <summary>
    /// Batch process multiple drawables in parallel to improve performance
    /// </summary>
    private async Task<Dictionary<GDrawable, string>> BatchResaveYdd(IEnumerable<GDrawable> drawables, int maxParallelism = 4, IProgress<int> progress = null)
    {
        var result = new Dictionary<GDrawable, string>();
        var semaphore = new SemaphoreSlim(maxParallelism, maxParallelism);
        var tasks = new List<Task>();
        int completed = 0;
        int total = drawables.Count();

        foreach (var drawable in drawables)
        {
            tasks.Add(Task.Run(async () =>
            {
                await semaphore.WaitAsync();
                try
                {
                    var path = await ResaveYdd(drawable);
                    lock (result)
                    {
                        result[drawable] = path;
                        completed++;
                        progress?.Report(1);
                    }
                }
                finally
                {
                    semaphore.Release();
                }
            }));
        }

        await Task.WhenAll(tasks);
        return result;
    }

    public async Task<string> ResaveYdd(GDrawable dr)
    {
        try
        {
            string inputPath = dr.FullFilePath;
            string uniqueFileName = $"{dr.Id}_{Path.GetFileName(inputPath)}";
            string outputPath = Path.Combine(_buildTempFolderPath, uniqueFileName);

            // If drawable is encrypted or has no embedded textures, just copy the original file without processing
            if (dr?.IsEncrypted == true || dr.Details?.EmbeddedTextures == null || dr.Details.EmbeddedTextures.Count == 0 || dr.Details.EmbeddedTextures.All(x => x.Value.Details.Width == 0))
            {
                return inputPath;
            }

            var texturesToProcess = dr.Details.EmbeddedTextures.Where(kvp =>
            {
                var embeddedDto = kvp.Value;
                return embeddedDto.IsOptimizedDuringBuild || embeddedDto.HasReplacement || embeddedDto.OriginalName != embeddedDto.Details.Name;
            });

            if (!texturesToProcess.Any())
            {
                return inputPath;
            }

            var fileBytes = await FileHelper.ReadAllBytesAsync(inputPath);
            var yddFile = new YddFile();
            await yddFile.LoadAsync(fileBytes);

            var drawable = yddFile.Drawables.FirstOrDefault()
                          ?? throw new InvalidOperationException($"No drawables found in YDD: {inputPath}");

            if (drawable.ShaderGroup.TextureDictionary == null)
            {
                var dict = new TextureDictionary();
                drawable.ShaderGroup.TextureDictionary = dict;

                drawable.ShaderGroup.TextureDictionaryPointer = 1;

                drawable.ShaderGroup.TextureDictionary.Dict = new Dictionary<uint, Texture>();
                drawable.ShaderGroup.TextureDictionary.Textures = new ResourcePointerList64<Texture> { data_items = [] };
                drawable.ShaderGroup.TextureDictionary.TextureNameHashes = new ResourceSimpleList64_uint { data_items = [] };
            }

            var texturesToAdd = new List<Texture>();
            var textureHashesToAdd = new List<uint>();

            foreach (var kvp in texturesToProcess)
            {
                var embeddedDto = kvp.Value;

                var originalTexturePair = drawable.ShaderGroup.TextureDictionary.Dict
                    .FirstOrDefault(x => x.Value?.Name == embeddedDto.OriginalName);

                // If original texture doesn't exist but we have a replacement, add it as new texture
                if (originalTexturePair.Value == null && embeddedDto.HasReplacement)
                {
                    Texture newTexture;
                    if (embeddedDto.IsOptimizedDuringBuild)
                    {
                        var dds = DDSIO.GetDDSFile(embeddedDto.ReplacementTextureData);
                        var optimizedBytes = await ImgHelper.Optimize(dds, embeddedDto.OptimizeDetails);
                        if (optimizedBytes == null)
                        {
                            LogHelper.Log($"Skipping corrupted embedded texture: {embeddedDto.Details.Name} in drawable {dr.Name}", LogType.Warning);
                            continue;
                        }
                        newTexture = DDSIO.GetTexture(optimizedBytes);
                    }
                    else
                    {
                        newTexture = embeddedDto.ReplacementTextureData;
                    }

                    newTexture.Name = embeddedDto.Details.Name;
                    newTexture.NameHash = JenkHash.GenHash(newTexture.Name);

                    var texList = drawable.ShaderGroup.TextureDictionary.Textures.data_items?.ToList() ?? [];
                    texList.Add(newTexture);

                    drawable.ShaderGroup.TextureDictionary.BuildFromTextureList(texList);

                    bool isSpec = embeddedDto.Details.Type.Contains("specular", StringComparison.OrdinalIgnoreCase);
                    bool isBump = embeddedDto.Details.Type.Contains("normal", StringComparison.OrdinalIgnoreCase);

                    foreach (var shader in drawable.ShaderGroup.Shaders.data_items)
                    {
                        var plist = shader.ParametersList;
                        var parameters = plist.Parameters;
                        var hashes = plist.Hashes;

                        for (int i = 0; i < parameters.Length; i++)
                        {
                            string samplerName = hashes[i].ToString();

                            // normal map
                            if (isBump && samplerName.Equals("bumpsampler", StringComparison.OrdinalIgnoreCase))
                            {
                                parameters[i].DataType = 0;
                                parameters[i].Data = newTexture;
                                break;
                            }

                            // specular map
                            if (isSpec && samplerName.Equals("specsampler", StringComparison.OrdinalIgnoreCase))
                            {
                                parameters[i].DataType = 0;
                                parameters[i].Data = newTexture;
                                break;
                            }
                        }
                    }

                    continue;
                }

                if (originalTexturePair.Value == null)
                {
                    LogHelper.Log($"Original texture '{embeddedDto.OriginalName}' not found in TextureDictionary for drawable {dr.Name}. Skipping.", LogType.Warning);
                    continue;
                }

                Texture textureToUpdate;
                if (embeddedDto.HasReplacement && embeddedDto.IsOptimizedDuringBuild)
                {
                    var dds = DDSIO.GetDDSFile(embeddedDto.ReplacementTextureData);
                    var optimizedBytes = await ImgHelper.Optimize(dds, embeddedDto.OptimizeDetails);
                    if (optimizedBytes == null)
                    {
                        LogHelper.Log($"Skipping corrupted embedded texture: {embeddedDto.Details.Name} in drawable {dr.Name}", LogType.Warning);
                        continue;
                    }
                    textureToUpdate = DDSIO.GetTexture(optimizedBytes);
                }
                else if (embeddedDto.HasReplacement)
                {
                    textureToUpdate = embeddedDto.ReplacementTextureData;
                }
                else if (embeddedDto.IsOptimizedDuringBuild)
                {
                    var dds = DDSIO.GetDDSFile(originalTexturePair.Value);
                    var optimizedBytes = await ImgHelper.Optimize(dds, embeddedDto.OptimizeDetails);
                    if (optimizedBytes == null)
                    {
                        LogHelper.Log($"Skipping corrupted embedded texture: {embeddedDto.Details.Name} in drawable {dr.Name}", LogType.Warning);
                        continue;
                    }
                    textureToUpdate = DDSIO.GetTexture(optimizedBytes);
                }
                else
                {
                    textureToUpdate = originalTexturePair.Value;
                }

                if (textureToUpdate.Name != embeddedDto.Details.Name)
                {
                    textureToUpdate.Name = embeddedDto.Details.Name;
                    textureToUpdate.NameHash = JenkHash.GenHash(textureToUpdate.Name);
                }

                if (embeddedDto.HasReplacement || embeddedDto.IsOptimizedDuringBuild)
                {
                    drawable.ShaderGroup.TextureDictionary.Dict[originalTexturePair.Key] = textureToUpdate;

                    var texturesList = drawable.ShaderGroup.TextureDictionary.Textures;
                    for (int i = 0; i < texturesList.Count; i++)
                    {
                        if (texturesList[i].Name == embeddedDto.OriginalName)
                        {
                            texturesList[i] = textureToUpdate;
                            break;
                        }
                    }
                }

                foreach (var shader in drawable.ShaderGroup.Shaders.data_items)
                {
                    var parameters = shader.ParametersList.Parameters;
                    var hashes = shader.ParametersList.Hashes;

                    for (int i = 0; i < hashes.Length && i < parameters.Length; i++)
                    {
                        if (parameters[i].Data is CodeWalker.GameFiles.Texture embeddedTex)
                        {
                            if (embeddedTex.Name == embeddedDto.OriginalName)
                            {
                                parameters[i].Data = textureToUpdate;
                            }
                        }
                        else if (parameters[i].Data is TextureBase tb)
                        {
                            var referencedTexture = drawable.ShaderGroup.TextureDictionary?.Lookup(tb.NameHash);
                            if (referencedTexture?.Name == embeddedDto.OriginalName)
                            {
                                tb.Name = textureToUpdate.Name;
                                tb.NameHash = JenkHash.GenHash(textureToUpdate.Name);
                            }
                        }
                    }
                }
            }

            byte[] outputBytes = yddFile.Save();
            var testload = new YddFile();

            await File.WriteAllBytesAsync(outputPath, outputBytes);

            return outputPath;
        }
        catch (Exception ex)
        {
            LogHelper.Log($"Exception occurred while processing file: {dr.Name}\nException: {ex}", Views.LogType.Error);
            throw;
        }
    }

    private static string RemoveInvalidChars(string input)
    {
        return string.Concat(input.Split(Path.GetInvalidFileNameChars()));
    }

    private static string GetGenderLetter(SexType sex)
    {
        return sex switch
        {
            SexType.male => "m",
            SexType.female => "f",
            _ => throw new ArgumentOutOfRangeException(nameof(sex), sex, "Wrong sexType GetGenderLetter")
        };
    }

    private static string GetPedName(SexType sex)
    {
        return sex switch
        {
            SexType.male => "mp_m_freemode_01",
            SexType.female => "mp_f_freemode_01",
            _ => throw new ArgumentOutOfRangeException(nameof(sex), sex, "Wrong sexType GetPedName")
        };
    }


    

    private void CleanupBuildOutputDirectory()
    {
        try
        {
            // only delete if the path explicitly ends with "build_output"
            if (!_baseBuildPath.EndsWith("build_output", StringComparison.OrdinalIgnoreCase))
            {
                LogHelper.Log($"Skipping cleanup: Build path does not end with 'build_output'. Path: {_baseBuildPath}", LogType.Warning);
                return;
            }

            // ensure the path is not a root directory
            if (Path.GetPathRoot(_baseBuildPath) == _baseBuildPath)
            {
                LogHelper.Log($"Skipping cleanup: Cannot delete root directory. Path: {_baseBuildPath}", LogType.Warning);
                return;
            }

            if (Directory.Exists(_baseBuildPath))
            {
                try
                {
                    Directory.Delete(_baseBuildPath, true);
                    LogHelper.Log($"Deleted existing build output directory: {_baseBuildPath}", LogType.Info);
                }
                catch (Exception ex)
                {
                    LogHelper.Log($"Failed to delete build output directory: {ex.Message}", LogType.Warning);
                }
            }

            Directory.CreateDirectory(_baseBuildPath);
        }
        catch (Exception ex)
        {
            LogHelper.Log($"Error during build output cleanup: {ex.Message}", LogType.Warning);
        }
    }
    private void CleanupBuildTempDirectory()
    {
        try
        {
            if (Directory.Exists(_buildTempFolderPath))
            {
                Directory.Delete(_buildTempFolderPath, true);
                LogHelper.Log($"Deleted build temp directory: {_buildTempFolderPath}", LogType.Info);
            }
        }
        catch (Exception ex)
        {
            LogHelper.Log($"Failed to clean up temp directory: {ex.Message}", LogType.Warning);
        }
    }

    #endregion
}
