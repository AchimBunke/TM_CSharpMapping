using GBX.NET;
using GBX.NET.Engines.MwFoundations;
using GBX.NET.Engines.Plug;
using TM_GenericMapping.Common;
using TM_GenericMapping.Messaging;

namespace TM_GenericMapping.Items.GbxConversion;

/// <summary>Settings of a .Sound.Gbx (CPlugSound) written for an audio file (convert-asset, AssetType Sound).
/// Defaults = the game's car one-shot sounds (Turbo / SpecialBoost_Start).</summary>
public class SoundConfig
{
    /// <summary>audio file (.wav 16-bit 44.1 kHz, mono for positional sounds), referenced relative to the .Sound.Gbx</summary>
    public string AudioFile { get; set; } = "";
    /// <summary>Direct (2D, no distance), Direct_w__attenuation (2D, quieter with distance), Spatialised (3D positional),
    /// Spatialised_Omni, ForceHard3d</summary>
    public CPlugSound.EMode Mode { get; set; } = CPlugSound.EMode.Spatialised;
    /// <summary>linear gain (1 = 0 dB; game sounds use 0.28 .. 1.41)</summary>
    public float Volume { get; set; } = 1f;
    public float Pitch { get; set; } = 1f;
    public bool IsLooping { get; set; }
    public bool IsContinuous { get; set; }
    public float Priority { get; set; } = 1f;
    /// <summary>distance (m) up to which the sound plays at full volume</summary>
    public float RefDistance { get; set; } = 24f;
    /// <summary>distance (m) where the sound is silent, -1 = no limit (game default)</summary>
    public float MaxDistance { get; set; } = -1f;
    /// <summary>how fast the sound gets quieter beyond RefDistance: 1 = game default, higher = faster,
    /// 0 = same volume at any distance (tested in game)</summary>
    public float RolloffFactor { get; set; } = 1f;
    /// <summary>pitch shift while the listener moves relative to the sound (on in most game sounds)</summary>
    public bool EnableDoppler { get; set; } = true;
    public float FadePlayDuration { get; set; }
    public float FadeStopDuration { get; set; }
    /// <summary>mixer group of the game's sound balance (13 = car one-shots like Turbo)</summary>
    public int BalanceGroup { get; set; } = 13;

    /// <summary>more audio files: written as CPlugSoundMulti (AudioFile = file 0, these = 1..n), like the game's
    /// UIRecord (bronze/silver/gold/nadeo) or PartDetached (random of 3)</summary>
    public List<string> AdditionalAudioFiles { get; set; } = [];
    /// <summary>multi sound: how a file is picked. Direct / Scale = by the sound node's intensity input (fx U22),
    /// ForceRandom = random, Distance = by distance (game sounds: Direct is the default even for one file)</summary>
    public CPlugSoundMulti.ESoundInputMapping InputMapping { get; set; } = CPlugSoundMulti.ESoundInputMapping.Direct;
    /// <summary>multi sound: random pitch variation per play (0.1 = +-10 %, game: 0 .. 0.15)</summary>
    public float PitchVariance { get; set; }
    /// <summary>multi sound: random volume variation per play (game: 0 .. 0.2)</summary>
    public float VolumeVariance { get; set; }
    /// <summary>multi sound: don't pick the same file twice in a row</summary>
    public bool AvoidDuplicates { get; set; } = true;
}

/// <summary>Writes .Sound.Gbx files (CPlugSound / CPlugSoundMulti) for audio files, like CPlugBitmapConverter for images</summary>
public class CPlugSoundConverter
{
    public const string ErrorNoAudioFile = "CPlugSoundConverter.NoAudioFile";
    public const string ErrorAudioFileNotFound = "CPlugSoundConverter.AudioFileNotFound";

    public ToolResult<CPlugSound> ConvertAndSave(SoundConfig config, string filePath)
    {
        var result = Convert(config);
        if (result.IsFailure)
            return result;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        result.Value.Save(filePath);
        return result;
    }

    public ToolResult<CPlugSound> Convert(SoundConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.AudioFile))
            return ToolResult.Fail<CPlugSound>(nameof(CPlugSoundConverter), ErrorNoAudioFile);
        foreach (var file in config.AdditionalAudioFiles.Prepend(config.AudioFile))
            if (!File.Exists(file))
                return ToolResult.Fail<CPlugSound>(nameof(CPlugSoundConverter), ErrorAudioFileNotFound, file);
        return ToolResult.Success(Create(config), nameof(CPlugSoundConverter));
    }

    static CPlugSound Create(SoundConfig config)
    {
        var multi = config.AdditionalAudioFiles.Count > 0 || config.PitchVariance > 0 || config.VolumeVariance > 0
            || config.InputMapping != CPlugSoundMulti.ESoundInputMapping.Direct ? new CPlugSoundMulti() : null;
        CPlugSound node = multi ?? new CPlugSound();
        // same chunks and versions as the game's TM2020 sounds (SpecialBoost_Start.Sound.gbx)
        node.CreateChunk<CPlugAudio.Chunk09001001>();
        node.CreateChunk<CPlugSound.Chunk0901A000>();
        var c0E = node.CreateChunk<CPlugSound.Chunk0901A00E>();
        c0E.Version = 9;
        var c0F = node.CreateChunk<CPlugSound.Chunk0901A00F>();
        c0F.Version = 12;
        node.CreateChunk<CPlugSound.Chunk0901A011>().Version = 0;
        node.CreateChunk<CPlugSound.Chunk0901A012>().Version = 0;
        node.CreateChunk<CPlugSound.Chunk0901A013>().Version = 0;

        node.Name = "";
        node.Mode = config.Mode;
        c0E.U01 = config.Volume;
        node.IsLooping = config.IsLooping;
        node.IsContinuous = config.IsContinuous;
        node.Priority = config.Priority;
        node.UseLowPassFilter = false;
        node.MaxDuplicates = 0;
        node.BalanceGroup = config.BalanceGroup;
        node.DuplicatesIntervalMin = 0;
        node.FadeStopDuration = config.FadeStopDuration;
        node.Pitch = config.Pitch;
        node.FadePlayDuration = config.FadePlayDuration;
        node.GroupDuplicate = "";

        node.RefDistance = config.RefDistance;
        node.MaxDistance = config.MaxDistance;
        node.RolloffFactor = config.RolloffFactor;
        node.EnableDoppler = config.EnableDoppler;
        node.DopplerFactor = 1f;
        c0F.U06 = 1f;                       // 1 in every game sound read so far
        node.RoomFxSend = config.Mode is CPlugSound.EMode.Direct or CPlugSound.EMode.Direct_w__attenuation ? 2 : 3;   // as the game's sounds
        node.Radius = -1f;

        node.SoundKind = CPlugSound.ESoundKind.Point;
        node.InsideConeAngle = 360;
        node.OutsideConeAngle = 360;
        node.ConeOutsideAttenuation = 1f;

        node.References.PlugFile.Descriptor = NodeRefUtils.CreateFile(config.AudioFile);
        if (multi is not null)
            FillMulti(multi, config);
        return node;
    }

    /// <summary>CPlugSoundMulti chunks as the game's TM2020 multi sounds (UIRecord, PartDetached): 001, 002 v3, 003 v2</summary>
    static void FillMulti(CPlugSoundMulti multi, SoundConfig config)
    {
        multi.CreateChunk<CPlugSoundMulti.Chunk09064001>();
        multi.CreateChunk<CPlugSoundMulti.Chunk09064002>().Version = 3;
        multi.CreateChunk<CPlugSoundMulti.Chunk09064003>().Version = 2;

        var extra = new NodeRefList<CMwNod>();
        for (var i = 0; i < config.AdditionalAudioFiles.Count; i++)
        {
            extra.Add((CMwNod)null!);
            extra.Get(i).Descriptor = NodeRefUtils.CreateFile(config.AdditionalAudioFiles[i]);
        }
        multi.AdditionalSounds2 = extra;
        multi.InputMapping = config.InputMapping;
        multi.PitchVariancePos = config.PitchVariance;
        multi.PitchVarianceNeg = config.PitchVariance;
        multi.VolumeVariance = config.VolumeVariance;
        multi.AvoidDuplicates = config.AvoidDuplicates;
        multi.AlternateParity = false;
        // one entry per file, always <-1, -1, 1> in the game's sounds
        multi.PreferedDistances = Enumerable.Repeat(new GBX.NET.Vec3(-1, -1, 1), 1 + config.AdditionalAudioFiles.Count).ToArray();
    }
}
