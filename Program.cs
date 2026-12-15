using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Text;
using CsvHelper;
using static fdata_dump.RDB_NameHash;

using p5spclib;
using p5spclib.Model.Intermediate;

namespace fdata_dump
{
    public enum FdataMode { Default, FEThreeHopes }

    public class Program
    {
        public static Dictionary<string, string> NameByHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // hash -> filename
        public static List<RDB_HashMap> ExtensionsDictionary = new List<RDB_HashMap>();

        public static List<string> OutputFileList = new List<string>();

        public static bool DEBUG = false;
        public static bool Log = true;

        public static FdataMode Mode = FdataMode.Default;

        public static string inPath = String.Empty;

        public static Dictionary<uint, string> TargetGroupingFolder = new Dictionary<uint, string>();


        public static KidsTypeInfoDb typeInfoDb;

        public static ConcurrentQueue<string> Errors = new ConcurrentQueue<string>();

        static string VersionString => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "?";

        // Prints an error and keeps it for error.txt
        public static void LogError(string message)
        {
            Console.WriteLine(message);
            Errors.Enqueue(message);
        }

        public static async Task Main(string[] args)
        {
            Stopwatch timer = new Stopwatch();
            timer.Start();

            Console.WriteLine($"Koei Tecmo FData extractor v{VersionString}\n");

            if (args.Length == 0)
            {
                Console.WriteLine("Usage: drag and drop the folder where the .fdata files are located (subfolders are checked).");
                Console.WriteLine("Optional arguments:");
                Console.WriteLine("  -v1 (or -fe) : Fallback to the FEW: Three Hopes / Nioh 3 format (normally detected automatically).");
                Console.WriteLine("  -l           : Disable (most) logging.");
                Console.WriteLine("\nPress any key to exit...");
                Console.ReadKey();
                return;
            }

            var optionalArgs = new Dictionary<string, bool>
            {
                { "-v1", false }, // v1 mode (FEW: Three Hopes / Nioh 3)
                { "-fe", false }, // legacy alias for -v1
                { "-l", false }   // Logging mode
            };

            // Check for optional arguments
            for (int i = 1; i < args.Length; i++)
            {
                if (optionalArgs.ContainsKey(args[i].ToLower()))
                {
                    optionalArgs[args[i].ToLower()] = true;
                }
                else
                {
                    Console.WriteLine($"Warning: Unknown argument '{args[i]}' will be ignored.");
                }
            }

            // Access the optional arguments
            bool isV1 = optionalArgs["-v1"] || optionalArgs["-fe"];
            bool disableLogging = optionalArgs["-l"];

            if (disableLogging) Log = false;

            await RunAsync(args[0], isV1 ? FdataMode.FEThreeHopes : FdataMode.Default);

            timer.Stop();
            // drop keys typed during the dump so a stray keypress doesn't close the window
            if (!Console.IsInputRedirected)
                while (Console.KeyAvailable) Console.ReadKey(true);

            Console.WriteLine($"\nDone! Time elapsed: {timer.Elapsed}\nPress any key to exit...");
            Console.ReadKey();
        }

        public static async Task RunAsync(string inputPath, FdataMode mode)
        {
            Errors.Clear();
            inPath = inputPath;
            try
            {
                DeleteStaleTempFiles();
                await RunPassesAsync(inputPath, mode);
            }
            catch (Exception ex)
            {
                LogError($"Fatal error: {ex}");
            }
            finally
            {
                WriteRunSummary(mode);
            }
        }

        // Prints how many output files got a real name and writes fdata_out/error.txt when anything failed
        static void WriteRunSummary(FdataMode mode)
        {
            string outDir = Path.Combine(inPath, "fdata_out");
            string errorPath = Path.Combine(outDir, "error.txt");
            string filelistPath = Path.Combine(outDir, "filelist-fdata-rdb.csv");

            if (Directory.Exists(outDir))
            {
                int total = 0, named = 0;
                foreach (string filePath in Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories))
                {
                    if (filePath == errorPath || filePath == filelistPath) continue;
                    total++;
                    if (!IsHashName(Path.GetFileNameWithoutExtension(filePath))) named++;
                }
                Console.WriteLine($"\n{named}/{total} files renamed");
            }

            try
            {
                if (Errors.IsEmpty)
                {
                    if (File.Exists(errorPath)) File.Delete(errorPath); // stale from an earlier run
                    return;
                }

                Directory.CreateDirectory(outDir);
                var lines = new List<string>
                {
                    $"Koei Tecmo FData extractor v{VersionString}",
                    $"Date: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                    $"Input: {inPath}",
                    $"Mode: {mode}",
                    $"Errors: {Errors.Count}",
                    ""
                };
                lines.AddRange(Errors);
                File.WriteAllLines(errorPath, lines);
                Console.WriteLine($"{Errors.Count} error(s) logged to {errorPath}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not write {errorPath}: {ex.Message}");
            }
        }

        static bool IsHashName(string name) => name.Length == 8 && name.All(Uri.IsHexDigit);

        static async Task RunPassesAsync(string inputPath, FdataMode mode)
        {
            Mode = mode;
            OutputFileList.Clear();
            TargetGroupingFolder.Clear();

            string csv_path = Path.Combine(AppContext.BaseDirectory, "rdb_common.csv"); // get names csv from app folder
            NameByHash.Clear();
            foreach (var entry in ProcessRDBCSV(csv_path))
                NameByHash[entry.Hash] = entry.Name;

            string csv_ext_path = Path.Combine(AppContext.BaseDirectory, "rdb_extensions.csv"); // get extension dictionary csv from app folder
            ExtensionsDictionary = ProcessExtensionsCSV(csv_ext_path);

            string priority_list = Path.Combine(AppContext.BaseDirectory, "priority.txt");
            List<string> priorityList = File.ReadAllLines(priority_list).ToList();

            string objdb_list = Path.Combine(AppContext.BaseDirectory, "objdb.txt");
            List<string> objdbList = File.ReadAllLines(objdb_list).ToList();

            typeInfoDb = KidsTypeInfoDb.Load(Path.Combine(AppContext.BaseDirectory, "kidstypeinfodb.yml"));

            inPath = inputPath;

            string[] filePaths = Directory.GetFiles(inPath, "*.fdata*", SearchOption.AllDirectories);

            List<Task> tasks = new List<Task>();

            var sortedFilePaths = filePaths
                .Where(filePath => priorityList.Contains(Path.GetFileName(filePath)))
                .ToList();

            if (mode == FdataMode.FEThreeHopes) Console.WriteLine("-v1 set: Three Hopes / Nioh 3 format is used as a fallback when a file's format can't be detected.");

            // Process .name files first; the fdata holding them are found by scanning entry headers
            Console.WriteLine($"Scanning {filePaths.Length} fdata for name files...");
            bool[] hasNames = await Task.WhenAll(filePaths.Select(filePath => Task.Run(() => ContainsNameDatabase(filePath))));
            var nameFdataFiles = filePaths.Where((filePath, i) => hasNames[i]).ToList();
            Console.WriteLine(nameFdataFiles.Count > 0
                ? $"Found {nameFdataFiles.Count} fdata containing name files"
                : "No name files found; only built-in filenames will be used");

            foreach (string filePath in nameFdataFiles)
            {
                Console.WriteLine($"Processing {Path.GetRelativePath(inPath, filePath)} (contains name files)");
                tasks.Add(Task.Run(() => ProcessFileAsync(filePath)));
            }

            await Task.WhenAll(tasks);

            tasks.Clear(); // empty list

            ///////////////////// Process name files

            string[] namePaths = Directory.GetFiles(inPath, "*.name*", SearchOption.AllDirectories);

            List<Task<List<RDB_Names>>> tasks_ = new List<Task<List<RDB_Names>>>();
            foreach (string filePath in namePaths)
            {
                tasks_.Add(ProcessDotNameFiles(filePath));
            }

            List<RDB_Names>[] results = await Task.WhenAll(tasks_);
            int knownBefore = NameByHash.Count;

            List<RDB_Names> typeinfoNameList = new List<RDB_Names>();

            foreach (var result in results)
            {
                typeinfoNameList.AddRange(result);
            }

            /*foreach (var RDB_Names in typeinfoNameList)
            {
                Console.WriteLine($"{RDB_Names.Name} - {RDB_Names.Hash}");
            }*/

            foreach (var type_info_string in typeinfoNameList)
            {
                AddNamesFromDotName(type_info_string.Name, type_info_string.Hash);
            }

            if (OutputFileList.Count > 0)
            {
                Directory.CreateDirectory(Path.Combine(inPath, "fdata_out"));
                string outputFileName = Path.Combine(inPath, "fdata_out", "filelist-fdata-rdb.csv");
                File.WriteAllLines(outputFileName, OutputFileList.Distinct());
            }

            if (namePaths.Length > 0)
                Console.WriteLine($"Gathered {namePaths.Length} name files with {NameByHash.Count - knownBefore} new filenames");

            int renamed = RenameExtractedFiles();
            if (renamed > 0) Console.WriteLine($"Renamed {renamed} files extracted during the name pass");

            Console.WriteLine($"\nFinished Processing .name files");

            Console.WriteLine("Attempting to Pre-process important FData files to obtain grouping info...");
            foreach (string filePath in sortedFilePaths)
            {
                tasks.Add(Task.Run(() => ProcessFileAsync(filePath)));
            }

            await Task.WhenAll(tasks);

            tasks.Clear();

            foreach (string filePath in sortedFilePaths)
            {
                tasks.Add(Task.Run(() => ProcessFileAsync(filePath)));
            }

            await Task.WhenAll(tasks);

            tasks.Clear();

            string[] objdbPaths = Directory.GetFiles(inPath, "*.kidssingletondb*", SearchOption.AllDirectories);

            var objdbFiles = objdbPaths
                .Where(objdbPaths => objdbList.Contains(Path.GetFileName(objdbPaths)))
                .ToList();

            foreach (string filePath in objdbFiles)
            {
                ProcessOBJDBFiles(filePath);
            }

            Console.WriteLine($"\nFinished pre-processing");

            Console.WriteLine("Processing FData files...");
            foreach (string filePath in filePaths)
            {
                tasks.Add(Task.Run(() => ProcessFileAsync(filePath)));
            }

            await Task.WhenAll(tasks);

            tasks.Clear();

            string[] fileFilePaths = Directory.GetFiles(inPath, "*.file*", SearchOption.AllDirectories);

            Console.WriteLine("Processing .file files...");

            foreach (string filePath in fileFilePaths)
            {
                tasks.Add(Task.Run(() => ProcessFileFilesAsync(filePath)));
            }

            await Task.WhenAll(tasks);
        }

        public static void ProcessOBJDBFiles(string filePath)
        {
            try
            {
                KidsObjDb kidsObjDb2 = new KidsObjDb();
                kidsObjDb2.LoadBinary(typeInfoDb, filePath);

                string GroupName = Path.GetFileNameWithoutExtension(filePath);

                Console.WriteLine($"Processing OBJDB file {GroupName}");

                foreach (KidsObj obj in kidsObjDb2.Objects)
                {
                    // Console.WriteLine($"Object Type : [0x{obj.TypeHash} {obj.TypeName}] - Hash 0x{obj.Hash}");
                    foreach (var property in obj.Properties)
                    {
                        for (int i = 0; i < property.Values.Count; i++)
                        {
                            if (property.Type == KidsPropertyType.UInt32)
                            {
                                if (property.UInt32Values[i] > 0)
                                {
                                    TargetGroupingFolder[property.UInt32Values[i]] = GroupName;
                                    if (DEBUG) Console.WriteLine($"Adding hash 0x{property.UInt32Values[i]} to {GroupName}");
                                }
                                // Console.WriteLine($"Property : {property.Name} - 0x{property.UInt32Values[i]:X8}");
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogError("Error reading file: " + filePath + ": " + ex.Message);
            }
        }


        static readonly Regex LocaleFolder = new Regex("^[a-z]{2}[A-Z]{2}$");

        // fdata in a locale folder (e.g. enUS/0xd4e2f726.fdata) share file ktids with the other locales,
        // so their output goes to fdata_out/<locale>/ to keep every language's version
        static string GetOutputRoot(string fdataPath)
        {
            string outRoot = Path.Combine(inPath, "fdata_out");
            string relDir = Path.GetRelativePath(inPath, Path.GetDirectoryName(fdataPath)!);
            string? locale = relDir.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .LastOrDefault(part => LocaleFolder.IsMatch(part));
            return locale != null ? Path.Combine(outRoot, locale) : outRoot;
        }

        const uint NameDatabaseTypeKtid = 0xBF6B52C7; // TypeInfo::Resource::System::NameDatabaseFile
        const ulong IdrkMagic = 0x303030304B524449; // "IDRK0000"

        // Reads only the IDRK headers, so it's cheap even on huge fdata
        static bool ContainsNameDatabase(string filePath)
        {
            try
            {
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.RandomAccess);
                using var reader = new BinaryReader(stream);
                long pos = 0x10;
                while (pos + 0x30 <= stream.Length)
                {
                    stream.Position = pos;
                    if (reader.ReadUInt64() != IdrkMagic) return false;
                    ulong entrySize = reader.ReadUInt64();
                    stream.Position = pos + 0x28;
                    if (reader.ReadUInt32() == NameDatabaseTypeKtid) return true;
                    if (entrySize == 0) return false;
                    pos += (long)entrySize;
                    pos += (0x10 - pos % 0x10) % 0x10;
                }
            }
            catch (Exception ex)
            {
                LogError($"Error scanning {filePath} for .name files: {ex.Message}");
            }
            return false;
        }

        public static async Task ProcessFileAsync(string filePath)
        {
            string outRoot = GetOutputRoot(filePath);
            try
            {
                using (BinaryReader reader = new BinaryReader(File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                {
                    reader.BaseStream.Position = 0x10;
                    if (Log) Console.WriteLine($"Processing FData file {Path.GetFileName(filePath)}");

                    long IDRKOffset = 0;

                    while (reader.BaseStream.Position < reader.BaseStream.Length)
                    {
                        if (DEBUG) Console.WriteLine($"IDRK at 0x{reader.BaseStream.Position:X}");
                        IDRKOffset = reader.BaseStream.Position;

                        RDB.RdbEntry entry = RDB.ReadEntry(reader);

                        string ext = getExtensionFromKTIDInfo(entry.TypeInfoKtid);
                        string fname = $"{entry.FileKtid:X8}.{ext}".ToLower();

                        fname = getPredefinedName(fname); // check if name matches in csv

                        // if (DEBUG) Console.WriteLine($"Expected filename is {fname}");

                        string groupFolder = "System";

                        string fullName = Path.Combine(outRoot, GetTargetGroupingFolder(entry.FileKtid, entry.TypeInfoKtid), ext);
                        Directory.CreateDirectory(fullName);
                        string outputPath = Path.Combine(fullName, fname);

                        if (!File.Exists(outputPath))
                        {
                            if (Log) Console.WriteLine($"Extracting FData file {Path.GetFileName(filePath)} target file {fname}");

                            try
                            {
                                WriteOutputFile(outputPath, output => ExtractEntryData(reader, entry, output, fname));
                            }
                            catch (Exception ex)
                            {
                                LogError($"Error extracting {fname} from {filePath}: {ex.Message}");
                            }
                        }
                        if (DEBUG) Console.WriteLine($"RDB Data end at 0x{reader.BaseStream.Position:X}");

                        reader.BaseStream.Position = IDRKOffset + (long)entry.EntrySize;
                        reader.BaseStream.Position += ((0x10 - reader.BaseStream.Position % 0x10) % 0x10);

                        if (DEBUG) Console.WriteLine($"After padding 0x{reader.BaseStream.Position:X}");
                        if (DEBUG) Console.WriteLine();
                    }

                    if (Log) Console.WriteLine($"Finished processing FData file {Path.GetFileName(filePath)}");
                }
            }
            catch (Exception ex)
            {
                LogError("Error reading file: " + filePath + ": " + ex.Message);
            }
        }

        static void ExtractEntryData(BinaryReader reader, RDB.RdbEntry entry, Stream output, string fname)
        {
            // Compression type comes from the entry flags; compressed entries can have CompSize == FileSize
            uint flags = entry.Flags.Value;
            uint compressionType = RDB.GetCompressionType(flags);

            bool compressed;
            bool v1Chunks;

            if (compressionType != 0)
            {
                if (compressionType != 1 && compressionType != 4)
                    throw new NotSupportedException($"unsupported compression type {compressionType} (flags 0x{flags:X8})");
                compressed = true;
                v1Chunks = compressionType == 1;
            }
            else
            {
                // no compression flag; legacy size check in case a game doesn't set it
                compressed = entry.CompSize != entry.FileSize;
                v1Chunks = Mode == FdataMode.FEThreeHopes;
            }

            if (!compressed)
            {
                output.Write(ReadExactly(reader, (int)entry.FileSize));
                if (DEBUG) Console.WriteLine($"File {fname} is not compressed; skipping decompression step");
                return;
            }

            ulong remaining = entry.FileSize;
            while (remaining > 0)
            {
                uint zsize;
                if (v1Chunks)
                {
                    zsize = reader.ReadUInt32();
                    if (DEBUG) Console.WriteLine($"zsize 0x{zsize:X} at 0x{reader.BaseStream.Position - 4:X}");
                }
                else
                {
                    zsize = reader.ReadUInt16();
                    if (DEBUG) Console.WriteLine($"zsize 0x{zsize:X} at 0x{reader.BaseStream.Position - 2:X}");
                    reader.ReadInt64(); // junk padding
                }

                int chunkSize = remaining > 16384 ? 16384 : (int)remaining;
                byte[] decompressed = DecompressStream(ReadExactly(reader, (int)zsize), chunkSize);
                if (decompressed.Length != chunkSize)
                    throw new InvalidDataException($"chunk decompressed to {decompressed.Length} bytes, expected {chunkSize}");
                output.Write(decompressed);
                remaining -= (ulong)chunkSize;
            }
        }

        // BinaryReader.ReadBytes silently returns fewer bytes at end of stream; a short read means truncated input
        static byte[] ReadExactly(BinaryReader reader, int count)
        {
            byte[] data = reader.ReadBytes(count);
            if (data.Length != count)
                throw new EndOfStreamException($"fdata ends early: needed {count} bytes, got {data.Length}");
            return data;
        }

        // Write to a temp file and rename once complete, so interrupted runs don't leave partial files behind
        const string TempSuffix = ".fdtmp";

        // Removes temp files left behind by a killed run
        static void DeleteStaleTempFiles()
        {
            string outDir = Path.Combine(inPath, "fdata_out");
            if (!Directory.Exists(outDir)) return;
            foreach (string tmp in Directory.EnumerateFiles(outDir, "*" + TempSuffix, SearchOption.AllDirectories))
            {
                try { File.Delete(tmp); } catch { /* best effort */ }
            }
        }

        static void WriteOutputFile(string outputPath, Action<Stream> writeContent)
        {
            // unique per write: the same file can be extracted concurrently from more than one fdata
            string tmpPath = Path.Combine(Path.GetDirectoryName(outputPath)!,
                                          $"{Path.GetFileName(outputPath).Replace('.', '_')}_{Guid.NewGuid():N}{TempSuffix}");
            try
            {
                using (FileStream output = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    writeContent(output);
                }

                try
                {
                    File.Move(tmpPath, outputPath);
                }
                catch (IOException) when (File.Exists(outputPath))
                {
                }
            }
            finally
            {
                try { File.Delete(tmpPath); } catch { /* best effort */ }
            }
        }

        public static byte[] DecompressStream(byte[] compresseddata, int decompressedSize)
        {
            Stream compressedStream = new MemoryStream(compresseddata, false);
            using (MemoryStream decompressedMemoryStream = new MemoryStream(decompressedSize))
            {
                using (ZLibStream deflateStream = new ZLibStream(compressedStream, CompressionMode.Decompress))
                {
                    byte[] buffer = new byte[4096];
                    int bytesRead;

                    while ((bytesRead = deflateStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        decompressedMemoryStream.Write(buffer, 0, bytesRead);
                    }
                }

                return decompressedMemoryStream.ToArray();
            }
        }

        static async Task<List<RDB_Names>> ProcessDotNameFiles(string filePath)
        {
            List<RDB_Names> fileResults = new List<RDB_Names>();

            try
            {
                using (BinaryReader reader = new BinaryReader(File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                {
                    reader.BaseStream.Position = 0x18;
                    if (Log) Console.WriteLine($"Processing .name file {Path.GetFileName(filePath)}");

                    long IRNKOffset = 0;

                    while (reader.BaseStream.Position < reader.BaseStream.Length)
                    {
                        IRNKOffset = reader.BaseStream.Position;
                        if (DEBUG) Console.WriteLine($"IRNK at 0x{IRNKOffset}");
                        ulong Magic = reader.ReadUInt64();

                        uint entrySize = reader.ReadUInt32();
                        uint Field04 = reader.ReadUInt32();
                        uint pointerCount = reader.ReadUInt32();

                        List<uint> pointers = new List<uint>();

                        for (int i = 0; i < pointerCount; i++)
                        {
                            pointers.Add(reader.ReadUInt32());
                        }

                        reader.BaseStream.Position = IRNKOffset + pointers[0];
                        if (DEBUG) Console.WriteLine($"First String at at 0x{reader.BaseStream.Position:X}");
                        string targetName = ReadNullTerminatedString(reader);

                        reader.BaseStream.Position = IRNKOffset + pointers[1];
                        if (DEBUG) Console.WriteLine($"Second String at at 0x{reader.BaseStream.Position:X}");
                        string typeInfoString = ReadNullTerminatedString(reader);

                        fileResults.Add(new RDB_Names { Hash = typeInfoString, Name = targetName });

                        reader.BaseStream.Position = IRNKOffset + (long)entrySize;
                        reader.BaseStream.Position += ((4 - reader.BaseStream.Position % 4) % 4);

                        if (DEBUG) Console.WriteLine();
                    }

                    if (Log) Console.WriteLine($"Finished processing .name file {Path.GetFileName(filePath)}");
                }
            }
            catch (Exception ex)
            {
                LogError("Error reading file: " + filePath + ": " + ex.Message);
            }

            return fileResults;
        }

        public static string getExtensionFromKTIDInfo( uint ktid_typeinfo )
        {
            foreach (RDB_HashMap hashEntry in ExtensionsDictionary)
            {
                if (hashEntry.ktid_typeinfo.ToLower() == $"{ktid_typeinfo:X8}".ToLower())
                {
                    return hashEntry.extension;
                }
            }

            return $"{ktid_typeinfo:X8}";
        }

        public static async Task ProcessFileFilesAsync(string filePath)
        {
            try
            {
                using (BinaryReader reader = new BinaryReader(File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                {
                    if (Log) Console.WriteLine($"Processing .file file {Path.GetFileName(filePath)}");

                    ulong magic = reader.ReadUInt64();

                    if (magic != 0x303030304B524449)
                    {
                        LogError($"Error reading file: {filePath}: invalid magic, not IDRK, found 0x{magic:X16}");
                        return;
                    }

                    reader.BaseStream.Position = 0x24;

                    uint FileKtid = reader.ReadUInt32();
                    uint TypeInfoKtid = reader.ReadUInt32();

                    if (TypeInfoKtid != 0x0d34474d)
                    {
                        Console.WriteLine($"{Path.GetFileName(filePath)} is not a SRST file; skipping");
                        return;
                    }

                    string fname = $"{FileKtid:X8}.srst".ToLower();

                    fname = getPredefinedName(fname); // check if name matches in csv

                    string groupFolder = "RRPreview";

                    string fullName = Path.Combine(inPath, "fdata_out", groupFolder, "srst");
                    Directory.CreateDirectory(fullName);
                    string outputPath = Path.Combine(fullName, fname);

                    if (File.Exists(outputPath))
                    {
                        Console.WriteLine($"Skipping .file file {Path.GetFileName(filePath)} target file {fname}; file already exists");
                        return;
                    }

                    int bytesToSkip = 0x38;

                    WriteOutputFile(outputPath, output =>
                    {
                        reader.BaseStream.Seek(bytesToSkip, SeekOrigin.Begin);
                        reader.BaseStream.CopyTo(output);
                    });

                    if (Log) Console.WriteLine($"Finished processing .file file {Path.GetFileName(filePath)}");
                }
            }
            catch (Exception ex)
            {
                LogError("Error reading file: " + filePath + ": " + ex.Message);
            }
        }

        public static List<RDB_Names> ProcessRDBCSV(string csvData)
        {
            using (var reader = new StreamReader(csvData))
            using (var csv = new CsvReader(reader, CultureInfo.InvariantCulture))
            {
                return csv.GetRecords<RDB_Names>().ToList();
            }
        }

        public static string GetTargetGroupingFolder(uint fileHash, uint typeInfo)
        {
            if (typeInfo == 0xbf6b52c7)
            {
                return "System";
            }
            else if (typeInfo == 0x20a6a0bb)
            {
                return "KIDSSystemResource";
            }
            else if (typeInfo == 0x0d34474d || typeInfo == 0xbbd39f2d)
            {
                return "RRPreview";
            }

            if (TargetGroupingFolder.TryGetValue(fileHash, out string name))
            {
                return name;
            }

            return "Root";
        }

        public static List<RDB_HashMap> ProcessExtensionsCSV(string csvData)
        {
            using (var reader = new StreamReader(csvData))
            using (var csv = new CsvReader(reader, CultureInfo.InvariantCulture))
            {
                return csv.GetRecords<RDB_HashMap>().ToList();
            }
        }

        // Files dumped before the .name pass (the debug fdata) still have hash names; rename any that are now known
        static int RenameExtractedFiles()
        {
            string outDir = Path.Combine(inPath, "fdata_out");
            if (!Directory.Exists(outDir)) return 0;
            int renamed = 0;

            foreach (string filePath in Directory.GetFiles(outDir, "*", SearchOption.AllDirectories))
            {
                string hash = Path.GetFileNameWithoutExtension(filePath);
                if (hash.Length != 8 || !NameByHash.TryGetValue(hash, out string? name)) continue;

                string target = Path.Combine(Path.GetDirectoryName(filePath)!, name);
                if (File.Exists(target))
                    File.Delete(filePath); // re-extracted on a resumed run; the named copy already exists
                else
                    File.Move(filePath, target);
                renamed++;
            }
            return renamed;
        }

        public static string getPredefinedName( string filename )
        {
            return NameByHash.TryGetValue(Path.GetFileNameWithoutExtension(filename), out string? name) ? name : filename;
        }

        // TypeInfo::Resource::* entries (e.g. AOT3) store the exact string the file ktid is hashed from:
        // "R_<EXT>［name］" or a plain filename like "foo.kidsobjdb". TypeInfo::Object::* entries (older games)
        // store a bare name whose type implies the extensions.
        public static void AddNamesFromDotName(string rawName, string typeInfoType)
        {
            if (typeInfoType.StartsWith("TypeInfo::Resource::"))
            {
                string open = "［", close = "］";
                int openIndex = rawName.IndexOf(open);
                string hash = HashString(rawName);
                string baseName, ext;

                if (rawName.StartsWith("R_") && openIndex > 2 && rawName.EndsWith(close))
                {
                    ext = rawName.Substring(2, openIndex - 2).ToLower();
                    baseName = rawName.Substring(openIndex + open.Length, rawName.Length - openIndex - open.Length - close.Length);
                }
                else
                {
                    ext = Path.GetExtension(rawName).TrimStart('.');
                    baseName = Path.GetFileNameWithoutExtension(rawName);
                }

                foreach (char c in Path.GetInvalidFileNameChars())
                    baseName = baseName.Replace(c, '_');

                NameByHash[hash] = ext.Length > 0 ? $"{baseName}.{ext}" : baseName;
                OutputFileList.Add($"{ext},{hash},{baseName}");
                return;
            }

            if (!typeInfoType.StartsWith("TypeInfo::Object::")) return; // render/task graph nodes, not files

            GetNameHashesFromTypeInfo(RemoveHashSuffixPrefix(rawName), typeInfoType);
        }

        public static void GetNameHashesFromTypeInfo(string fileName, string typeInfoType)
        {
            string targetName = String.Empty;

            if (typeInfoType == "TypeInfo::Object::3D::Displayset::Model")
            {
                targetName = $"{fileName}.g1m";
                NameByHash[Hash(targetName)] = targetName;
                OutputFileList.Add($"g1m,{Hash(targetName)},{fileName}");
                
                targetName = $"{fileName}.ktid";
                NameByHash[Hash(targetName)] = targetName;
                OutputFileList.Add($"ktid,{Hash(targetName)},{fileName}");
                
                targetName = $"{fileName}.mtl";
                NameByHash[Hash(targetName)] = targetName;
                OutputFileList.Add($"mtl,{Hash(targetName)},{fileName}");
                
                targetName = $"{fileName}.grp";
                NameByHash[Hash(targetName)] = targetName;
                OutputFileList.Add($"grp,{Hash(targetName)},{fileName}");
                
                targetName = $"{fileName}.oid";
                NameByHash[Hash(targetName)] = targetName;
                OutputFileList.Add($"oid,{Hash(targetName)},{fileName}");
                
                targetName = $"{fileName}.oidex";
                NameByHash[Hash(targetName)] = targetName;
                OutputFileList.Add($"oidex,{Hash(targetName)},{fileName}");
                
                targetName = $"{fileName}.swg";
                NameByHash[Hash(targetName)] = targetName;
                OutputFileList.Add($"swg,{Hash(targetName)},{fileName}");
                
                targetName = $"{fileName}.rigbin";
                NameByHash[Hash(targetName)] = targetName;
                OutputFileList.Add($"rigbin,{Hash(targetName)},{fileName}");

            }
            else if (typeInfoType == "TypeInfo::Object::DopeSheet::Sound")
            {
                targetName = $"{fileName}.srsa";
                NameByHash[Hash(targetName)] = targetName;
                OutputFileList.Add($"srsa,{Hash(targetName)},{fileName}");

                targetName = $"{fileName}.srst";
                NameByHash[Hash(targetName)] = targetName;
                OutputFileList.Add($"srst,{Hash(targetName)},{fileName}");
            }
            else if (typeInfoType == "TypeInfo::Object::Animation::Data::Model::G1A")
            {
                targetName = $"{fileName}.g1a";
                NameByHash[Hash(targetName)] = targetName;
                OutputFileList.Add($"g1a,{Hash(targetName)},{fileName}");
            }
            else if (typeInfoType == "TypeInfo::Object::Render::Texture::Static")
            {
                string truncatedString = fileName.IndexOf("MPR") != -1 ? fileName.Substring(fileName.IndexOf("MPR")) : fileName;

                targetName = $"{fileName}.g1t";
                NameByHash[Hash(targetName)] = targetName;
                OutputFileList.Add($"g1t,{Hash(targetName)},{fileName}");

                if (fileName.Contains("MPR"))
                {
                    targetName = $"{truncatedString}.g1t";
                    NameByHash[Hash(targetName)] = targetName;
                    OutputFileList.Add($"g1t,{Hash(targetName)},{truncatedString}");
                }
            }

        }

        public class RDB_Names
        {
            public string Hash { get; set; }
            public string Name { get; set; }
        }

        public class RDB_HashMap
        {
            public string ktid_typeinfo { get; set; }
            public string extension { get; set; }
        }

        static string ReadNullTerminatedString(BinaryReader reader) // why is this not already a thing, hello?
        {
            using (MemoryStream ms = new MemoryStream())
            {
                byte currentByte;
                while ((currentByte = reader.ReadByte()) != 0)
                {
                    ms.WriteByte(currentByte);
                }

                // Convert the collected bytes to a UTF-8 string
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }
}
