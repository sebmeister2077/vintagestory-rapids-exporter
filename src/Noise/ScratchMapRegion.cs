using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;

namespace RapidsExporter.Noise
{
    /// <summary>
    /// In-memory map region that is never loaded into or saved by the server. Only the 2D maps used by
    /// terrain generation are filled; it exists so GenMaps' own force-landform/climate routines can run on it.
    /// </summary>
    internal sealed class ScratchMapRegion : IMapRegion
    {
        public Dictionary<string, IntDataMap2D> BlockPatchMaps { get; set; } = new();
        public Dictionary<string, ByteDataMap2D> AnimalSpawnMaps { get; set; } = new();
        public IntDataMap2D BiomeMap { get; set; } = new();
        public IntDataMap2D ShrubMap { get; set; } = new();
        public IntDataMap2D ForestMap { get; set; } = new();
        public IntDataMap2D BeachMap { get; set; } = new();
        public IntDataMap2D OceanMap { get; set; } = new();
        public IntDataMap2D UpheavelMap { get; set; } = new();
        public IntDataMap2D LandformMap { get; set; } = new();
        public IntDataMap2D ClimateMap { get; set; } = new();
        public IntDataMap2D GeologicProvinceMap { get; set; } = new();
        public IntDataMap2D[] RockStrata { get; set; } = Array.Empty<IntDataMap2D>();

        [Obsolete("Use Get/Set/RemoveModData instead")]
        public Dictionary<string, byte[]> ModData { get; } = new();
        public Dictionary<string, IntDataMap2D> ModMaps { get; } = new();
        public Dictionary<string, IntDataMap2D> OreMaps { get; } = new();
        public IntDataMap2D OreMapVerticalDistortTop { get; } = new();
        public IntDataMap2D OreMapVerticalDistortBottom { get; } = new();
        public List<GeneratedStructure> GeneratedStructures { get; } = new();
        public ushort[] TerrainMap { get; set; } = Array.Empty<ushort>();
        public long[] RiversMap { get; set; } = Array.Empty<long>();
        public bool DirtyForSaving { get; set; }

        public void SetModdata(string key, byte[] data) { }
        public void RemoveModdata(string key) { }
        public byte[] GetModdata(string key) => null!;
        public void SetModdata<T>(string key, T data) { }
        public T GetModdata<T>(string key) => default!;
        public void AddGeneratedStructure(GeneratedStructure generatedStructure) => GeneratedStructures.Add(generatedStructure);
        public void AddGeneratedStructures(IEnumerable<GeneratedStructure> generatedStructure) => GeneratedStructures.AddRange(generatedStructure);
        public void UpdateLowResTerrainPadding(IMapRegion mapRegion, int dx, int dz, int mapSize) { }
    }
}
