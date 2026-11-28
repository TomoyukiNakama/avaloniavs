using System;
using System.IO;
using System.Runtime.InteropServices;

namespace AvaloniaVs.Previewer
{
    public enum AssemblyPlatform
    {
        Unknown,
        AnyCpu,
        /// <summary>AnyCPU with "Prefer 32-bit": ignored by "dotnet exec", runs natively.</summary>
        AnyCpuPrefer32Bit,
        X86,
        X64,
        Arm64,
    }

    /// <summary>
    /// Picks the dotnet.exe whose architecture can run the app being previewed. A process can't load an assembly built
    /// for another architecture, so an x86-only app needs the x86 host even on x64 Windows. Port of AvaloniaRider's
    /// DotNetHostArchitecture.kt (which gets the non-native hosts from Rider; here they are located on disk).
    /// </summary>
    public static class DotNetHostLocator
    {
        public sealed class Result
        {
            public string? HostPath { get; set; }
            public AssemblyPlatform Platform { get; set; }
            public string? Error { get; set; }
        }

        public static Result ForAssembly(string assemblyPath) =>
            Select(ReadPlatform(assemblyPath), RuntimeInformation.OSArchitecture, File.Exists);

        /// <summary>Pure selection logic (testable): which host runs an assembly of <paramref name="platform"/>.</summary>
        internal static Result Select(AssemblyPlatform platform, Architecture os, Func<string, bool> exists)
        {
            Result Native() => new Result { Platform = platform, HostPath = PreviewerProcess.FindDotNetHost() };
            Result NonNative(Architecture required, params string[] candidates)
            {
                if (os == required) return Native();
                foreach (var candidate in candidates)
                {
                    if (!string.IsNullOrEmpty(candidate) && exists(candidate))
                        return new Result { Platform = platform, HostPath = candidate };
                }
                return new Result
                {
                    Platform = platform,
                    Error = $"The app is built for {Describe(platform)}, but no {Describe(platform)} .NET runtime was found " +
                            $"(looked for {string.Join(", ", candidates)}). Install the {Describe(platform)} .NET runtime or build the app as AnyCPU.",
                };
            }

            var programFiles = Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? "";
            switch (platform)
            {
                case AssemblyPlatform.X86:
                    return NonNative(Architecture.X86,
                        Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT(x86)")),
                        Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT_X86")),
                        Path.Combine(programFilesX86, "dotnet", "dotnet.exe"));
                case AssemblyPlatform.X64:
                    return NonNative(Architecture.X64,
                        Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT_X64")),
                        Path.Combine(programFiles, "dotnet", "x64", "dotnet.exe"), // x64 emulation on Arm64 Windows
                        os == Architecture.X64 ? Path.Combine(programFiles, "dotnet", "dotnet.exe") : "");
                case AssemblyPlatform.Arm64:
                    return NonNative(Architecture.Arm64);
                default:
                    return Native(); // AnyCPU (with or without Prefer 32-bit) runs on the native host
            }
        }

        private static string Combine(string? root) => string.IsNullOrEmpty(root) ? "" : Path.Combine(root, "dotnet.exe");

        private static string Describe(AssemblyPlatform platform) => platform switch
        {
            AssemblyPlatform.X86 => "x86",
            AssemblyPlatform.X64 => "x64",
            AssemblyPlatform.Arm64 => "Arm64",
            _ => platform.ToString(),
        };

        /// <summary>Reads the target platform of a managed assembly from its PE/COFF and CLI headers.</summary>
        public static AssemblyPlatform ReadPlatform(string path)
        {
            try
            {
                using var reader = new BinaryReader(File.OpenRead(path));
                var stream = reader.BaseStream;
                if (reader.ReadUInt16() != 0x5A4D) return AssemblyPlatform.Unknown; // "MZ"
                stream.Position = 0x3C;
                var peOffset = reader.ReadInt32();
                stream.Position = peOffset;
                if (reader.ReadUInt32() != 0x00004550) return AssemblyPlatform.Unknown; // "PE\0\0"

                var machine = reader.ReadUInt16();
                var sectionCount = reader.ReadUInt16();
                stream.Position += 12;
                var optionalHeaderSize = reader.ReadUInt16();
                stream.Position += 2; // characteristics
                var optionalHeader = stream.Position;
                var magic = reader.ReadUInt16(); // 0x10B PE32, 0x20B PE32+
                var dataDirectories = optionalHeader + (magic == 0x20B ? 112 : 96);
                stream.Position = dataDirectories + 14 * 8; // IMAGE_DIRECTORY_ENTRY_COM_DESCRIPTOR
                var cliRva = reader.ReadUInt32();
                if (cliRva == 0) return AssemblyPlatform.Unknown; // not a managed assembly

                // Map the CLI header RVA to a file offset through the section table.
                stream.Position = optionalHeader + optionalHeaderSize;
                long cliOffset = -1;
                for (var i = 0; i < sectionCount; i++)
                {
                    stream.Position = optionalHeader + optionalHeaderSize + i * 40 + 8;
                    var virtualSize = reader.ReadUInt32();
                    var virtualAddress = reader.ReadUInt32();
                    reader.ReadUInt32(); // SizeOfRawData
                    var rawPointer = reader.ReadUInt32();
                    if (cliRva >= virtualAddress && cliRva < virtualAddress + Math.Max(virtualSize, 1))
                    {
                        cliOffset = rawPointer + (cliRva - virtualAddress);
                        break;
                    }
                }
                if (cliOffset < 0) return AssemblyPlatform.Unknown;
                stream.Position = cliOffset + 16; // cb, major, minor, metadata (8 bytes) -> Flags
                var flags = reader.ReadUInt32();
                const uint Required32Bit = 0x2, Preferred32Bit = 0x20000;

                switch (machine)
                {
                    case 0x8664: return AssemblyPlatform.X64;
                    case 0xAA64: return AssemblyPlatform.Arm64;
                    case 0x014C:
                        if ((flags & Required32Bit) == 0) return AssemblyPlatform.AnyCpu;
                        return (flags & Preferred32Bit) != 0 ? AssemblyPlatform.AnyCpuPrefer32Bit : AssemblyPlatform.X86;
                    default: return AssemblyPlatform.Unknown;
                }
            }
            catch (Exception)
            {
                return AssemblyPlatform.Unknown;
            }
        }
    }
}
