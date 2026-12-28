using System.Diagnostics;
using System.Text;
using Shared.Core.PackFiles.Models;
using Shared.Core.PackFiles.Models.Containers;
using Shared.Core.PackFiles.Models.FileSources;
using Shared.Core.PackFiles.Utility;
using Shared.Core.Settings;

namespace Shared.Core.PackFiles.Serialization
{
    public record FileCompressionInfo(CompressionFormat IntendedCompressionFormat, bool DecompressBeforeSaving);

    public class PackFileWriteInformation(PackFile pf, string fullFileName, long sizePosition, FileCompressionInfo compressionInfo)
    {
        public PackFile PackFile { get; set; } = pf;
        public string FullFileName { get; set; } = fullFileName;
        public long SizePosition { get; set; } = sizePosition;
        public FileCompressionInfo CompressionInfo { get; set; } = compressionInfo;
    }

    public static class PackFileSerializerWriter
    {
        private static readonly ILogger _logger = Logging.CreateStatic(typeof(PackFileSerializerWriter));
        private static readonly IReadOnlyList<(string Path, string Content)> PackFileCorruptionDetectionFiles =
        [
            (@"!!!packfile_corruction_detection\packfile_corruction_detection_1.txt", "This file is here to validate that the packfile has not been corrupted while saving. This is check 1"),
            (@"packfile_corruction_detection\packfile_corruction_detection_2.txt", "This file is here to validate that the packfile has not been corrupted while saving. This is check 2"),
            (@"zzzz_packfile_corruction_detection\packfile_corruction_detection_3.txt", "This file is here to validate that the packfile has not been corrupted while saving. This is check 3")
        ];

        public static void SaveToByteArray(string outputFileName, PackFileContainer container, BinaryWriter writer, GameInformation currentGameInformation)
        {
            var stopWatch = Stopwatch.StartNew();

            var ignoredFilePaths = container.PackFileSettings.IgnoredFilesWhenSerializing
                .Where(x => string.IsNullOrWhiteSpace(x) == false)
                .Select(PathNormalization.NormalizeFileName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var enableCorruptionDetection = container.PackFileSettings.EnablePackFileCorruptionDetection;
            var allFiles = container.GetAllFiles();
            var filesToSerialize = allFiles.Where(x => ignoredFilePaths.Contains(x.Key) == false && (!enableCorruptionDetection || !IsCorruptionDetectionFile(x.Key)));
            var sortedFiles = filesToSerialize.OrderBy(x => x.Key, PackFileSortHelper.PathComparer).ToList();

            if (enableCorruptionDetection)
                AddCorruptionDetectionFiles(sortedFiles);

            var numFiles = sortedFiles.Count;
            var packFileName = container.Name;
            _logger.Here().Information("Saving packfile {PackFileName} v={PackFileVersion} with {NumFiles} files to {OutputFileName}. Current game = {Game}", packFileName, container.Header.Version, numFiles, outputFileName, currentGameInformation.DisplayName);

            if (container.Header.HasEncryptedData || container.Header.HasEncryptedIndex)
                throw new InvalidOperationException("Saving encrypted packs is not supported.");

            var headerSpecificBytes = ComputeFileHeaderSpecificByte(container);
            var fileNamesOffset = ComputeFileNameOffset(headerSpecificBytes, sortedFiles);

            // Update and write header
            container.Header.FileCount = (uint)numFiles;
            WriteHeader(container.Header, (uint)fileNamesOffset, writer);

            // Write the core of the file
            var fileMetaDataTable = BuildMetaDataTable(sortedFiles, container, currentGameInformation);
            SerializeFileTable(fileMetaDataTable, container, writer);
            SerializeFileBlob(outputFileName, fileMetaDataTable, container, writer);

            if (enableCorruptionDetection)
                ValidateCorruptionDetectionFiles(outputFileName, writer);
            
            stopWatch.Stop();
            _logger.Here().Information("Saving packfile {PackFileName} completed in {ElapsedMilliseconds} ms", packFileName, stopWatch.ElapsedMilliseconds);
        }

        private static bool IsCorruptionDetectionFile(string relativePath)
        {
            var normalizedPath = PathNormalization.NormalizeFileName(relativePath);
            var fileName = Path.GetFileName(normalizedPath);
            return PackFileCorruptionDetectionFiles.Any(x =>
                string.Equals(normalizedPath, PathNormalization.NormalizeFileName(x.Path), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, Path.GetFileName(x.Path), StringComparison.OrdinalIgnoreCase));
        }

        private static void AddCorruptionDetectionFiles(List<KeyValuePair<string, PackFile>> sortedFiles)
        {
            foreach (var detectionFile in PackFileCorruptionDetectionFiles)
            {
                var bytes = Encoding.UTF8.GetBytes(detectionFile.Content);
                var packFile = new PackFile(Path.GetFileName(detectionFile.Path), new MemorySource(bytes));
                sortedFiles.Add(new KeyValuePair<string, PackFile>(detectionFile.Path, packFile));
            }

            sortedFiles.Sort((left, right) => PackFileSortHelper.PathComparer.Compare(left.Key, right.Key));
        }

        private static void ValidateCorruptionDetectionFiles(string outputFileName, BinaryWriter writer)
        {
            writer.Flush();
            var stream = writer.BaseStream;
            if (!stream.CanRead || !stream.CanSeek)
                throw new InvalidOperationException("Packfile corruption detection requires a readable, seekable output stream.");

            var originalPosition = stream.Position;
            stream.Position = 0;
            var loadedPack = PackFileSerializerLoader.Load(outputFileName, stream.Length, new BinaryReader(stream, Encoding.UTF8, leaveOpen: true), new CaPackDuplicateFileResolver());
            stream.Position = originalPosition;

            foreach (var detectionFile in PackFileCorruptionDetectionFiles)
            {
                var packFile = loadedPack.FindFile(detectionFile.Path)
                    ?? throw new InvalidDataException($"Packfile corruption detection failed. Missing validation file '{detectionFile.Path}'.");

                var actualContent = Encoding.UTF8.GetString(packFile.DataSource is PackedFileSource packedFileSource
                    ? packedFileSource.ReadData(stream)
                    : packFile.DataSource.ReadData());
                if (!string.Equals(actualContent, detectionFile.Content, StringComparison.Ordinal))
                    throw new InvalidDataException($"Packfile corruption detection failed. Validation file '{detectionFile.Path}' had unexpected content.");
            }
        }

        static void WriteHeader(PFHeader header, uint fileContentSize, BinaryWriter writer)
        {
            _logger.Here().Information("Starting write Header");

            var packFileTypeStr = PackFileVersionConverter.ToString(header.Version);        // 4
            foreach (var c in packFileTypeStr)
                writer.Write(c);

            writer.Write(header.ByteMask);                                                  // 8
            writer.Write(header.DependantFiles.Count);                                      // 12

            var pack_file_index_size = 0;
            foreach (var file in header.DependantFiles)
                pack_file_index_size += Encoding.UTF8.GetByteCount(file) + 1;

            writer.Write(pack_file_index_size);                                             // 16
            writer.Write(header.FileCount);                                                 // 20
            writer.Write(fileContentSize);                                                  // 24

            switch (header.Version)
            {
                case PackFileVersion.PFH0:
                    break;// Nothing needed to do
                case PackFileVersion.PFH2:
                case PackFileVersion.PFH3: // 64 bit timestamp
                    writer.Write(0);
                    writer.Write(0);
                    break;
                case PackFileVersion.PFH4:
                case PackFileVersion.PFH5:
                    if (header.HasExtendedHeader)
                        throw new Exception("Not supported packfile type");

                    writer.Write(PFHeader.DefaultTimeStamp);
                    break;

                default:
                    throw new Exception("Not supported packfile type");
            }

            foreach (var file in header.DependantFiles)
            {
                var fileNameBytes = Encoding.UTF8.GetBytes(file);
                writer.Write(fileNameBytes);
                writer.Write((byte)0);
            }

            _logger.Here().Information("Finished writing");
        }

        static long ComputeFileHeaderSpecificByte(PackFileContainer container)
        {
            long headerSpecificBytes = 0;
            if (container.Header.HasIndexWithTimeStamp)
                headerSpecificBytes += 4;
            if (container.Header.Version == PackFileVersion.PFH5)
                headerSpecificBytes += 1;

            return headerSpecificBytes;
        }

        static long ComputeFileNameOffset(long headerSpecificBytePerFile, IList<KeyValuePair<string, PackFile>> sortedFileList)
        {
            long fileNamesOffset = 0;
            foreach (var file in sortedFileList)
            {
                var fileSize = 4;
                var zeroTerminator = 1;
                var fileNameBytes = Encoding.UTF8.GetByteCount(file.Key);
                fileNamesOffset += fileSize + headerSpecificBytePerFile + fileNameBytes + zeroTerminator;
            }

            return fileNamesOffset;
        }
         
        public static FileCompressionInfo DetermineFileCompression(PackFileVersion outputPackFileVersion, GameInformation currentGameInformation, string fullFileName, CompressionFormat currentFileCompressionFormat)
        {
            var doesGameSupportCompression = FileCompression.DoesGameSupportCompression(currentGameInformation);
            var compressIfPossible = doesGameSupportCompression && outputPackFileVersion == PackFileVersion.PFH5;

            var targetFileCompressionFormat = FileCompression.GetCompressionFormat(currentGameInformation, fullFileName);
            var isFileCompressed = currentFileCompressionFormat != CompressionFormat.None;

            if (isFileCompressed == false)
            {
                if (compressIfPossible)
                {
                    // Case 1 - Not a compressed file, going to a packfile/game with compression
                    return new FileCompressionInfo(targetFileCompressionFormat, true);
                }
                else
                {
                    // Case 2 - Not a compressed file, going to a packfile/game without compression
                    return new FileCompressionInfo(CompressionFormat.None, false);
                }
            }
            else
            {
                if (compressIfPossible)
                {
                    // Case 3 - A compressed file, going to a packfile/game with compression. Same target and source format
                    if (currentFileCompressionFormat == targetFileCompressionFormat)
                        return new FileCompressionInfo(targetFileCompressionFormat, false);

                    // Case 4 - A compressed file, going to a packfile/game with compression. Different target and source format
                    return new FileCompressionInfo(targetFileCompressionFormat, true);
                }
                else
                {
                    // Case 5 - A compressed file, going to a packfile/game without compression
                    return new FileCompressionInfo(CompressionFormat.None, true);
                }
            }
        }

        public static List<PackFileWriteInformation> BuildMetaDataTable(IList<KeyValuePair<string, PackFile>> sortedFiles, PackFileContainer container, GameInformation currentGameInformation)
        {
            _logger.Here().Information("Starting to build FileTable");

            var filesToWrite = new List<PackFileWriteInformation>();
            foreach (var file in sortedFiles)
            {
                var packFile = file.Value;
                var fileCompressionInfo = DetermineFileCompression(container.Header.Version, currentGameInformation, file.Key, packFile.DataSource.CompressionFormat);
                filesToWrite.Add(new PackFileWriteInformation(packFile, file.Key, 0, fileCompressionInfo));
            }

            _logger.Here().Information("Finished building FileTable");

            return filesToWrite;
        }

        static void SerializeFileTable(List<PackFileWriteInformation> fileMetaData, PackFileContainer container, BinaryWriter writer)
        {
            _logger.Here().Information("Starting SerializeFileTable");

            // Write file table
            // FileStartPosition
            // TimeStamp
            // CompressionFlag
            // FileName
            // ZeroTerminator for FileName
            foreach (var file in fileMetaData)
            {
                // File size placeholder (rewritten later)
                var sizePosition = writer.BaseStream.Position;
                writer.Write(0);
                file.SizePosition = sizePosition;   

                // Timestamp
                if (container.Header.HasIndexWithTimeStamp)
                    writer.Write(0);

                // Even if we do not compress - we alsways need to write the flag for PFH5
                if (container.Header.Version == PackFileVersion.PFH5)
                {
                    var shouldCompress = file.CompressionInfo.IntendedCompressionFormat != CompressionFormat.None;
                    writer.Write(shouldCompress);
                }

                // Filename
                var fileNameBytes = Encoding.UTF8.GetBytes(file.FullFileName);
                writer.Write(fileNameBytes);
                writer.Write((byte)0); // Zero terminator
            }

            _logger.Here().Information("Finished SerializeFileTable");
        }

        // How many files are read, compressed and verified at a time. The results are written in
        // table order, so the output is identical to doing it one by one; the limit bounds the
        // memory held for the files in flight.
        private const int BlobPreparationBatchSize = 16;

        private sealed record PreparedBlob(byte[] Data, uint UncompressedSize, bool ShouldCompress);

        static PreparedBlob PrepareBlob(PackFileWriteInformation fileMetaData)
        {
            var packFile = fileMetaData.PackFile;
            byte[] data;
            uint uncompressedSize = 0;

            var shouldCompress = fileMetaData.CompressionInfo.IntendedCompressionFormat != CompressionFormat.None;
            if (!shouldCompress)
            {
                // Read file data
                if (fileMetaData.CompressionInfo.DecompressBeforeSaving == false && packFile.DataSource is PackedFileSource packedFileSource)
                    data = packedFileSource.ReadDataWithoutDecompressing();
                else
                    data = packFile.DataSource.ReadData();
            }
            else
            {
                // The raw (possibly already compressed) bytes are replaced below, so only the
                // uncompressed data is read.
                var uncompressedData = packFile.DataSource.ReadData();
                uncompressedSize = (uint)uncompressedData.Length;

                // Compress the data into the right format
                var compressedData = FileCompression.Compress(uncompressedData, fileMetaData.CompressionInfo.IntendedCompressionFormat, fileMetaData.FullFileName);
                data = compressedData;

                // Validate new compression
                var decompressedData = FileCompression.Decompress(compressedData, uncompressedData.Length, fileMetaData.CompressionInfo.IntendedCompressionFormat);
                if (decompressedData.Length != uncompressedData.Length)
                    throw new InvalidDataException($"Decompressed bytes {decompressedData.Length:N0} does not match the expected uncompressed bytes {uncompressedData.Length:N0}.");
            }

            return new PreparedBlob(data, uncompressedSize, shouldCompress);
        }

        static void SerializeFileBlob(string outputFileName, List<PackFileWriteInformation> fileMetaDataTabel, PackFileContainer container, BinaryWriter writer)
        {
            _logger.Here().Information("Starting SerializeFileBlob");

            for (var batchStart = 0; batchStart < fileMetaDataTabel.Count; batchStart += BlobPreparationBatchSize)
            {
                var batchCount = Math.Min(BlobPreparationBatchSize, fileMetaDataTabel.Count - batchStart);
                var prepared = new PreparedBlob[batchCount];
                if (batchCount == 1)
                {
                    prepared[0] = PrepareBlob(fileMetaDataTabel[batchStart]);
                }
                else
                {
                    try
                    {
                        Parallel.For(0, batchCount, index => prepared[index] = PrepareBlob(fileMetaDataTabel[batchStart + index]));
                    }
                    catch (AggregateException ex) when (ex.InnerExceptions.Count > 0)
                    {
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerExceptions[0]).Throw();
                    }
                }

                for (var index = 0; index < batchCount; index++)
                {
                    var fileMetaData = fileMetaDataTabel[batchStart + index];
                    var packFile = fileMetaData.PackFile;
                    var data = prepared[index].Data;
                    var uncompressedSize = prepared[index].UncompressedSize;
                    var shouldCompress = prepared[index].ShouldCompress;

                    // Write the data
                    var offset = writer.BaseStream.Position;
                    writer.Write(data);

                    // Patch the size from the position stored earlier
                    var currentPosition = writer.BaseStream.Position;
                    writer.BaseStream.Position = fileMetaData.SizePosition;
                    writer.Write(data.Length);
                    writer.BaseStream.Position = currentPosition;

                    // Update DataSource
                    var packedFileSourceParent = new PackedFileSourceParent { FilePath = outputFileName };
                    packFile.DataSource = new PackedFileSource(
                        packedFileSourceParent,
                        offset,
                        data.Length,
                        false,     // We do not encrypt
                        shouldCompress,
                        fileMetaData.CompressionInfo.IntendedCompressionFormat,
                        uncompressedSize);
                }
            }

            _logger.Here().Information("Finished SerializeFileBlob");
        }

        
    }
}
