// This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
// Copyright (c) 2026 RZeroF1.
// If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.
namespace RZeroF1.Minecraft.SeedMap;

public static partial class Api
{
    private static VersionCapability ModernCapability(VersionInfo version)
    {
        string release = version.Key;
        int minor = int.Parse(release.Split('.')[1], System.Globalization.CultureInfo.InvariantCulture);
        string nativeProfile = ReleaseToNative[release];
        string biomeProfile = release switch
        {
            "1.14" => "cubiomes-1.14.4",
            "1.21" or "1.21.1" => "cubiomes-1.21.3",
            "1.21.4" => "cubiomes-1.21-winter-drop",
            _ when minor == 21 && release is not ("1.21.2" or "1.21.3") => "cubiomes-1.21.5-pr162",
            _ => "cubiomes-" + nativeProfile
        };
        string structureProfile = release switch
        {
            "1.14" => "cubiomes-1.14",
            "1.21" or "1.21.1" => "cubiomes-1.21.1",
            "1.21.5" or "1.21.6" or "1.21.7" or "1.21.8" => "cubiomes-1.21.5-1.21.8-strongholds",
            _ => biomeProfile
        };
        bool modern26 = release.StartsWith("26.", StringComparison.Ordinal);
        bool establishedModernQuery = !modern26 && minor <= 17;
        var structures = new[] { -1, 0, 1 }
            .SelectMany(dimension => Structures(version.Id, dimension))
            .Where(structure => structure.Id != 100)
            .Select(structure =>
            {
                bool exactBiomePredicate = structure.Id != 15;
                bool exactGenerationPoint = structure.Id != 15;
                VersionSupportStatus terrain = !establishedModernQuery && (structure.Id is 5 or 9 or 11 or 23)
                    ? VersionSupportStatus.Supported
                    : structure.Id is 1 or 2 or 9
                        ? VersionSupportStatus.Experimental
                        : structure.Id == 20
                            ? VersionSupportStatus.Supported
                            : VersionSupportStatus.Unsupported;
                var capability = new StructureCapability(structure.Id, structure.Key,
                    VersionSupportStatus.Supported,
                    terrain,
                    VersionSupportStatus.Unsupported)
                {
                    RawPlacement = VersionSupportStatus.Supported,
                    BiomePredicate = exactBiomePredicate ? VersionSupportStatus.Supported :
                        structure.Id == 15 ? VersionSupportStatus.Unsupported : VersionSupportStatus.Experimental,
                    GenerationPoint = exactGenerationPoint ? VersionSupportStatus.Supported :
                        structure.Id == 15 ? VersionSupportStatus.Unsupported : VersionSupportStatus.Experimental
                };
                return capability;
            })
            .ToArray();
        bool structuresSupported = structures.All(s => s.Candidates == VersionSupportStatus.Supported);
        bool biomesSupported = true;
        string notes = modern26
            ? "26.1–26.4 的群系噪声、26.3 废弃营地与结构生成点、26.4 末地环与气候距离修订已接入；尚未独立对照 26.x 游戏 JAR。完整结构方块生成不属于支持范围。"
            : establishedModernQuery
                ? "精确 JAR 的五尺度群系、三维度、128 强要塞、矿井 RNG 及已登记结构的位置谓词已独立对照；完整结构方块生成仍未声明。"
                : "27 个精确 JAR 的群系、三维度、128 强要塞、placement 与逐结构生成点已独立对照；默认主世界 WORLD_SURFACE_WG/OCEAN_FLOOR_WG 和 Village、Mansion、Ruined Portal、Trail Ruins 的基础高度判定已验证。Desert Pyramid、Jungle Temple 的附加 Terrain 检查仍为近似；完整结构方块生成不属于支持范围。";
        return new(release, biomeProfile, structureProfile, version.Id,
            structuresSupported ? VersionSupportStatus.Supported : VersionSupportStatus.Experimental,
            biomesSupported ? VersionSupportStatus.Supported : VersionSupportStatus.Experimental,
            structuresSupported ? VersionSupportStatus.Supported : VersionSupportStatus.Experimental,
            VersionSupportStatus.Supported,
            modern26 ? VersionVerificationStatus.NativeSmoke : VersionVerificationStatus.GameJarAlgorithms, notes)
        {
            Strongholds = VersionSupportStatus.Supported,
            StructureCapabilities = Array.AsReadOnly(structures)
        };
    }
}
