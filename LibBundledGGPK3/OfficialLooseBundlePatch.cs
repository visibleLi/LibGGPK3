using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using LibBundle3;
using LibGGPK3;
using BundleIndex = LibBundle3.Index;
using LibGGPK3.Records;

namespace LibBundledGGPK3;

/// <summary>
/// Thrown when the embedded Bundles2/_.index.bin content no longer matches what this library
/// last recorded (typically because the game updated in the meantime). Lets callers distinguish
/// "the game changed under us" from any other failure without matching an exception message.
/// </summary>
public sealed class OfficialLooseBundlePatchOutdatedException(string message) : InvalidOperationException(message);

/// <summary>
/// State and rollback data for official-client loose bundle patches.
/// </summary>
public sealed class OfficialLooseBundlePatchState {
	public string ContentPath { get; set; } = "";
	public string GameDirectory { get; set; } = "";
	public string IndexBackupPath { get; set; } = "";
	public string OriginalIndexSha256 { get; set; } = "";
	public string PatchedIndexSha256 { get; set; } = "";
	public List<string> LooseFiles { get; set; } = [];
	public Dictionary<string, string> PreExistingFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
	public Dictionary<string, string> PreExistingBackupPaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);

	private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

	public static string GetStateDirectory(string contentPath) {
		var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(contentPath))));
		return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LibGGPK3", "OfficialLooseBundlePatch", key);
	}

	public static string GetStatePath(string contentPath) => Path.Combine(GetStateDirectory(contentPath), "state.json");

	public static OfficialLooseBundlePatchState? Load(string contentPath) {
		var statePath = GetStatePath(contentPath);
		if (!File.Exists(statePath))
			return null;
		var state = JsonSerializer.Deserialize<OfficialLooseBundlePatchState>(File.ReadAllText(statePath), JsonOptions)
			?? throw new InvalidDataException($"Patch state is empty: {statePath}");
		state.PreExistingFiles ??= new(StringComparer.OrdinalIgnoreCase);
		return state;
	}

	public void Save() {
		Directory.CreateDirectory(Path.GetDirectoryName(IndexBackupPath)!);
		File.WriteAllText(GetStatePath(ContentPath), JsonSerializer.Serialize(this, JsonOptions));
	}

	public void DeleteState() {
		var directory = GetStateDirectory(ContentPath);
		if (Directory.Exists(directory))
			Directory.Delete(directory, true);
	}
}

internal sealed class OfficialLooseBundleTransaction {
	public required OfficialLooseBundlePatchState State { get; init; }
	public required bool ExistingPatch { get; init; }
	public required string Directory { get; init; }
	public required string IndexSnapshotPath { get; init; }
	public required Dictionary<string, string> Snapshots { get; init; }
	public required string? PreviousStateJson { get; init; }
	public required OfficialLooseBundleFactory Factory { get; init; }
	public required List<string> CreatedBackupPaths { get; init; }
}

public static class OfficialLooseBundlePatch {
	public static string GetLooseBundlesDirectory(string contentPath) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(contentPath))!, "Bundles2");

	private static string GetCustomBundleDirectory(string contentPath) => Path.Combine(GetLooseBundlesDirectory(contentPath), "LibGGPK3");

	private static OfficialLooseBundleTransaction BeginTransaction(string contentPath, string looseBundlesDirectory, LibGGPK3.Records.FileRecord indexRecord, IEnumerable<string>? destinations = null) {
		var factory = (indexRecord.Ggpk as BundledGGPK)?.LooseBundleFactory
			?? throw new InvalidOperationException("Official patches require a loose-bundle factory.");
		if (!Path.GetFullPath(looseBundlesDirectory).Equals(factory.LooseBundlesDirectory, StringComparison.OrdinalIgnoreCase))
			throw new InvalidOperationException("The loose-bundle factory must use this Content.ggpk's Bundles2 directory.");
		var currentIndex = indexRecord.Read().ToArray();
		var existingState = OfficialLooseBundlePatchState.Load(contentPath);
		if (existingState is not null && !Convert.ToHexString(SHA256.HashData(currentIndex)).Equals(existingState.PatchedIndexSha256, StringComparison.OrdinalIgnoreCase))
			throw new OfficialLooseBundlePatchOutdatedException("The embedded index changed since the previous patch. Verify the game before discarding stale patch state.");
		var stateDirectory = OfficialLooseBundlePatchState.GetStateDirectory(contentPath);
		var state = existingState ?? new OfficialLooseBundlePatchState {
			ContentPath = Path.GetFullPath(contentPath),
			GameDirectory = Path.GetDirectoryName(Path.GetFullPath(contentPath))!,
			IndexBackupPath = Path.Combine(stateDirectory, "original.index.bin"),
			OriginalIndexSha256 = Convert.ToHexString(SHA256.HashData(currentIndex))
		};
		var previousStateJson = existingState is null ? null : File.ReadAllText(OfficialLooseBundlePatchState.GetStatePath(contentPath));
		factory.OwnedFiles.Clear();
		factory.RegisterOwnedFiles(state.LooseFiles.Except(state.PreExistingFiles.Keys, StringComparer.OrdinalIgnoreCase));
		factory.WrittenFiles.Clear();
		var transactionDirectory = Path.Combine(stateDirectory, "transactions", Guid.NewGuid().ToString("N"));
		var snapshots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		var createdBackupPaths = new List<string>();
		try {
			Directory.CreateDirectory(transactionDirectory);
			if (existingState is null)
				File.WriteAllBytes(state.IndexBackupPath, currentIndex);
			var indexSnapshotPath = Path.Combine(transactionDirectory, "index.bin");
			File.WriteAllBytes(indexSnapshotPath, currentIndex);
			foreach (var file in state.LooseFiles.Concat(destinations ?? []).Distinct(StringComparer.OrdinalIgnoreCase)) {
				ValidateStateBundlePath(contentPath, file);
				if (!File.Exists(file))
					continue;
				var snapshot = Path.Combine(transactionDirectory, "loose", snapshots.Count.ToString());
				Directory.CreateDirectory(Path.GetDirectoryName(snapshot)!);
				File.Copy(file, snapshot);
				snapshots.Add(file, snapshot);
				if (!state.LooseFiles.Contains(file, StringComparer.OrdinalIgnoreCase) && !state.PreExistingFiles.ContainsKey(file)) {
					var backup = Path.Combine(stateDirectory, "pre-existing-v2", Guid.NewGuid().ToString("N"));
					Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
					File.Copy(file, backup);
					state.PreExistingFiles.Add(file, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
					state.PreExistingBackupPaths.Add(file, backup);
					createdBackupPaths.Add(backup);
				}
			}
			return new() {
				State = state,
				ExistingPatch = existingState is not null,
				Directory = transactionDirectory,
				IndexSnapshotPath = indexSnapshotPath,
				PreviousStateJson = previousStateJson,
				Factory = factory,
				Snapshots = snapshots,
				CreatedBackupPaths = createdBackupPaths
			};
		} catch {
			if (existingState is null)
				state.DeleteState();
			else if (Directory.Exists(transactionDirectory))
				Directory.Delete(transactionDirectory, true);
			throw;
		}
	}

	private static void Complete(OfficialLooseBundleTransaction transaction, LibGGPK3.Records.FileRecord indexRecord) {
		transaction.State.PatchedIndexSha256 = Convert.ToHexString(SHA256.HashData(indexRecord.Read()));
		transaction.State.LooseFiles = transaction.State.LooseFiles.Concat(transaction.Factory.WrittenFiles)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.Where(file => File.Exists(file) && !transaction.State.PreExistingFiles.ContainsKey(file)).ToList();
		transaction.State.Save();
		Directory.Delete(transaction.Directory, true);
	}

	private static void Rollback(BundledGGPK ggpk, OfficialLooseBundleTransaction transaction, LibGGPK3.Records.FileRecord indexRecord) {
		ggpk.Index.DiscardBundleToWrite();
		indexRecord.Write(File.ReadAllBytes(transaction.IndexSnapshotPath), indexRecord.Hash);
		foreach (var file in transaction.Factory.WrittenFiles)
			if (!transaction.Snapshots.ContainsKey(file) && File.Exists(file))
				File.Delete(file);
		foreach (var (file, snapshot) in transaction.Snapshots) {
			Directory.CreateDirectory(Path.GetDirectoryName(file)!);
			File.Copy(snapshot, file, true);
		}
		if (!transaction.ExistingPatch)
			transaction.State.DeleteState();
		else {
			File.WriteAllText(OfficialLooseBundlePatchState.GetStatePath(transaction.State.ContentPath), transaction.PreviousStateJson!);
			Directory.Delete(transaction.Directory, true);
		}
		foreach (var backup in transaction.CreatedBackupPaths)
			if (File.Exists(backup))
				File.Delete(backup);
		CleanupCustomDirectory(transaction.State.ContentPath);
	}

	private static void ValidateStateBundlePath(string contentPath, string file) {
		var bundlesDirectory = Path.GetFullPath(GetLooseBundlesDirectory(contentPath));
		var full = Path.GetFullPath(file);
		var relative = Path.GetRelativePath(bundlesDirectory, full);
		if (relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(relative))
			throw new InvalidDataException($"Bundle is outside Bundles2: {file}");
	}

	private static void CleanupCustomDirectory(string contentPath) {
		var directory = GetCustomBundleDirectory(contentPath);
		if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
			Directory.Delete(directory);
	}

	/// <summary>
	/// Applies a resource-path ZIP, or a prepackaged index plus loose bundles under Bundles2.
	/// </summary>
	public static int ApplyZip(BundledGGPK ggpk, string contentPath, ZipArchive zip, Action<string>? progress = null) {
		var entries = zip.Entries.Where(e => !e.FullName.Replace('\\', '/').EndsWith('/')).ToArray();
		var indexEntries = entries.Where(e => e.FullName.Replace('\\', '/').Equals("Bundles2/_.index.bin", StringComparison.OrdinalIgnoreCase)).ToArray();
		if (indexEntries.Length == 0) {
			if (entries.Any(e => e.FullName.Replace('\\', '/').StartsWith("Bundles2/", StringComparison.OrdinalIgnoreCase)))
				throw new InvalidDataException("A bundle ZIP must contain Bundles2/_.index.bin; mixed ZIP forms are not supported.");
			return ApplyFiles(ggpk, contentPath, entries.Select(e => (e.FullName, (ReadOnlyMemory<byte>)ReadEntry(e))), progress);
		}
		if (indexEntries.Length != 1 || entries.Length < 2)
			throw new InvalidDataException("A prepackaged ZIP requires exactly one index and at least one bundle.");
		if (ggpk.Root["Bundles2"] is not DirectoryRecord bundles2 || bundles2["_.index.bin"] is not LibGGPK3.Records.FileRecord indexRecord)
			throw new FileNotFoundException($"Cannot find embedded Bundles2/_.index.bin in: {contentPath}");
		var looseDirectory = GetLooseBundlesDirectory(contentPath);
		var bundles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
		var bundlePathMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var entry in entries) {
			if (entry == indexEntries[0])
				continue;
			var name = entry.FullName.Replace('\\', '/');
			if (!name.StartsWith("Bundles2/", StringComparison.OrdinalIgnoreCase))
				throw new InvalidDataException($"Mixed resource/prepackaged ZIP forms are not supported: {name}");
			var relative = name["Bundles2/".Length..];
			if (!relative.EndsWith(".bundle.bin", StringComparison.OrdinalIgnoreCase))
				throw new InvalidDataException($"Invalid prepackaged bundle name: {name}");
			OfficialLooseBundleFactory.ResolveBundlePath(looseDirectory, relative);
			var destinationRelative = relative.Contains('/') ? relative : $"LibGGPK3/{relative}";
			var destination = OfficialLooseBundleFactory.ResolveBundlePath(looseDirectory, destinationRelative);
			if (!bundlePathMap.TryAdd(relative, destinationRelative))
				throw new InvalidDataException($"Duplicate bundle in ZIP: {name}");
			if (!bundles.TryAdd(destination, ReadEntry(entry)))
				throw new InvalidDataException($"Multiple ZIP bundles map to the same loose path: {destinationRelative}");
		}
		var indexData = ReadEntry(indexEntries[0]);
		// Index uses an unsafe table reader; check lengths before handing it external bytes.
		ValidateIndexLayout(indexData);
		// Read the current embedded bytes, not a possibly stale in-memory index from an earlier patch.
		var indexFactory = new IndexOnlyBundleFactory();
		using var sourceStream = new MemoryStream();
		sourceStream.Write(indexData);
		using (var current = new BundleIndex(new MemoryStream(indexRecord.Read().ToArray(), false), leaveOpen: false, parsePaths: false, indexFactory))
		using (var candidate = new BundleIndex(sourceStream, leaveOpen: true, parsePaths: false, indexFactory)) {
			var currentReferences = current.Bundles.ToArray()
				.Select(bundle => OfficialLooseBundleFactory.ResolveBundlePath(looseDirectory, bundle.Path))
				.ToHashSet(StringComparer.OrdinalIgnoreCase);
			// Snapshot the ZIP index before mutating any bundle records.
			var expectedBundles = candidate.Bundles.ToArray().Select(bundle => (
				Path: bundlePathMap.GetValueOrDefault(bundle.Path, bundle.Path), bundle.UncompressedSize)).ToArray();
			var expectedFiles = candidate.Files.Values.Select(file => (
				file.PathHash, file.BundleRecord.BundleIndex, file.Offset, file.Size)).ToArray();
			if (expectedBundles.Select(bundle => bundle.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != expectedBundles.Length)
				throw new InvalidDataException("Prepackaged bundle remapping would create duplicate index paths.");
			foreach (var bundle in candidate.Bundles.Span) {
				OfficialLooseBundleFactory.ResolveBundlePath(looseDirectory, bundle.Path);
				if (bundlePathMap.TryGetValue(bundle.Path, out var destinationRelative) && bundle.Path != destinationRelative)
					candidate.RenameBundle(bundle, destinationRelative[..^".bundle.bin".Length]);
			}
			candidate.Save(Oodle.Compressor.Invalid);
			var indexDataToWrite = sourceStream.ToArray();
			ValidateIndexLayout(indexDataToWrite);
			using var verified = new BundleIndex(new MemoryStream(indexDataToWrite, false), leaveOpen: false, parsePaths: false, indexFactory);
			if (verified.Bundles.Length != expectedBundles.Length)
				throw new InvalidDataException("Rewritten prepackaged index changed the bundle count.");
			for (var i = 0; i < expectedBundles.Length; ++i) {
				var actual = verified.Bundles.Span[i];
				if (actual.Path != expectedBundles[i].Path || actual.UncompressedSize != expectedBundles[i].UncompressedSize)
					throw new InvalidDataException("Rewritten prepackaged index changed bundle paths or uncompressed sizes beyond the requested remapping.");
			}
			if (verified.Files.Count != expectedFiles.Length)
				throw new InvalidDataException("Rewritten prepackaged index changed the file-entry count.");
			foreach (var file in expectedFiles) {
				if (!verified.Files.TryGetValue(file.PathHash, out var rewrittenFile)
					|| rewrittenFile.BundleRecord.BundleIndex != file.BundleIndex
					|| rewrittenFile.BundleRecord.Path != expectedBundles[file.BundleIndex].Path
					|| rewrittenFile.Offset != file.Offset || rewrittenFile.Size != file.Size)
					throw new InvalidDataException($"Rewritten prepackaged index changed file entry {file.PathHash:X16} beyond bundle path remapping.");
			}
			var newMissing = new List<string>();
			var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var bundle in verified.Bundles.Span) {
				var path = OfficialLooseBundleFactory.ResolveBundlePath(looseDirectory, bundle.Path);
				referenced.Add(path);
				if (!bundles.ContainsKey(path) && !File.Exists(path)
					&& (!bundles2.TryFindNode(bundle.Path, out var node) || node is not FileRecord)
					&& !currentReferences.Contains(path))
					newMissing.Add(bundle.Path);
			}
			if (newMissing.Count != 0)
				throw new InvalidDataException($"Prepackaged index introduces {newMissing.Count} missing bundle reference(s):{Environment.NewLine}"
					+ string.Join(Environment.NewLine, newMissing));
			foreach (var path in bundles.Keys)
				if (!referenced.Contains(path))
					throw new InvalidDataException($"ZIP bundle is not referenced by its index: {path}");
			// All ZIP/index validation above is read-only, before even creating transaction state.
			var transaction = BeginTransaction(contentPath, looseDirectory, indexRecord, bundles.Keys);
			try {
				foreach (var (path, data) in bundles) {
					Directory.CreateDirectory(Path.GetDirectoryName(path)!);
					using (var output = new FileStream(path, File.Exists(path) ? FileMode.Truncate : FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
						transaction.Factory.TrackWrittenFile(path);
						output.Write(data);
					}
					progress?.Invoke(Path.GetRelativePath(Path.GetDirectoryName(Path.GetFullPath(contentPath))!, path));
				}
				indexRecord.Write(indexDataToWrite, indexRecord.Hash);
				Complete(transaction, indexRecord);
				return bundles.Count;
			} catch {
				Rollback(ggpk, transaction, indexRecord);
				throw;
			}
		}
	}

	// Index.Save must preserve empty bundles and never touch bundle files during validation.
	private sealed class IndexOnlyBundleFactory : IBundleFactory {
		public bool CanWriteBundle(LibBundle3.Records.BundleRecord record) => false;
		public bool CanCreateBundle(string bundlePath) => false;
		public Bundle GetBundle(LibBundle3.Records.BundleRecord record) => throw new NotSupportedException();
		public Stream CreateBundle(string bundlePath) => throw new NotSupportedException();
		public bool DeleteBundle(string bundlePath) => throw new NotSupportedException();
	}

	private static byte[] ReadEntry(ZipArchiveEntry entry) {
		using var input = entry.Open();
		using var data = new MemoryStream();
		input.CopyTo(data);
		return data.ToArray();
	}

	private static void ValidateIndexLayout(byte[] indexData) {
		using var stream = new MemoryStream(indexData, false);
		using var reader = new BinaryReader(stream, Encoding.UTF8, true);
		if (stream.Length < 60)
			throw new InvalidDataException("Truncated index bundle header.");
		var size = reader.ReadInt32();
		var compressedSize = reader.ReadInt32();
		var headerSize = reader.ReadInt32();
		stream.Position = 36;
		var chunks = reader.ReadInt32();
		var chunkSize = reader.ReadInt32();
		if (size <= 0 || compressedSize < 0 || chunkSize <= 0 || chunks <= 0
			|| chunks != (size + (long)chunkSize - 1) / chunkSize || headerSize != 48L + chunks * 4L
			|| 12L + headerSize + compressedSize != stream.Length)
			throw new InvalidDataException("Invalid index bundle header lengths.");
		stream.Position = 60;
		long compressedTotal = 0;
		for (var i = 0; i < chunks; ++i) {
			var length = reader.ReadInt32();
			if (length <= 0 || length > Oodle.GetCompressedBufferSize(chunkSize))
				throw new InvalidDataException("Invalid index chunk length.");
			compressedTotal += length;
		}
		if (compressedTotal != compressedSize)
			throw new InvalidDataException("Invalid index compressed size.");
		using var bundle = new Bundle(stream, true);
		using var payload = new MemoryStream(bundle.ReadWithoutCache(), false);
		using var table = new BinaryReader(payload);
		int Count(int recordSize) {
			var count = table.ReadInt32();
			if (count < 0 || count > (payload.Length - payload.Position) / recordSize)
				throw new InvalidDataException("Truncated index table.");
			return count;
		}
		var sizes = new int[Count(8)];
		for (var i = 0; i < sizes.Length; ++i) {
			var length = table.ReadInt32();
			if (length <= 0 || length > payload.Length - payload.Position - 4)
				throw new InvalidDataException("Invalid index bundle name length.");
			payload.Position += length;
			sizes[i] = table.ReadInt32();
			if (sizes[i] < 0)
				throw new InvalidDataException("Negative bundle size in index.");
		}
		var files = Count(20);
		for (var i = 0; i < files; ++i) {
			table.ReadUInt64();
			var bundleId = table.ReadInt32();
			var offset = table.ReadInt32();
			var length = table.ReadInt32();
			if ((uint)bundleId >= (uint)sizes.Length || offset < 0 || length < 0 || offset + (long)length > sizes[bundleId])
				throw new InvalidDataException("Invalid file range in index.");
		}
		var directories = Count(20);
		if (directories == 0)
			throw new InvalidDataException("Index has no directory table.");
		payload.Position += directories * 16L;
		if (payload.Position > payload.Length)
			throw new InvalidDataException("Truncated index directory table.");
	}

	/// <summary>
	/// Writes each (path, content) pair into the already-open <paramref name="ggpk"/>'s index and
	/// saves it. Shared by <see cref="ApplyZip"/>, <see cref="ApplyFiles"/> and <see cref="ApplyFile"/>
	/// -- callers are responsible for the surrounding transaction (Begin/Complete/Rollback).
	/// </summary>
	private static int ApplyFilesCore(BundledGGPK ggpk, IEnumerable<(string Path, ReadOnlyMemory<byte> Content)> files, Action<string>? progress) {
		var count = 0;
		foreach (var (path, content) in files) {
			if (!ggpk.Index.TryGetFile(path, out var file))
				throw new FileNotFoundException($"Could not find file in embedded index: {path}");
			file.Write(content.Span, false);
			progress?.Invoke(path);
			++count;
		}
		ggpk.Index.Save();
		return count;
	}

	/// <summary>
	/// Applies a batch of file replacements (by absolute path in the bundle index) as a single
	/// official loose-bundle patch transaction. Used for batch/directory replace UI actions.
	/// </summary>
	public static int ApplyFiles(BundledGGPK ggpk, string contentPath, IEnumerable<(string Path, ReadOnlyMemory<byte> Content)> files, Action<string>? progress = null) {
		if (ggpk.Root["Bundles2"] is not DirectoryRecord bundles2 || bundles2["_.index.bin"] is not LibGGPK3.Records.FileRecord indexRecord)
			throw new FileNotFoundException($"Cannot find embedded Bundles2/_.index.bin in: {contentPath}");
		var transaction = BeginTransaction(contentPath, GetLooseBundlesDirectory(contentPath), indexRecord);
		try {
			var count = ApplyFilesCore(ggpk, files, progress);
			Complete(transaction, indexRecord);
			return count;
		} catch {
			Rollback(ggpk, transaction, indexRecord);
			throw;
		}
	}

	/// <summary>
	/// Applies a batch replace of every file under <paramref name="node"/> whose relative path exists
	/// under <paramref name="directoryPath"/> on disk, as a single official loose-bundle patch
	/// transaction (same begin/commit/rollback as <see cref="ApplyFiles"/>/<see cref="ApplyZip"/>).
	/// The file matching/walking itself is delegated to <see cref="BundleIndex.Replace(LibBundle3.Nodes.ITreeNode, string, BundleIndex.FileCallback?, bool)"/>.
	/// Used by UI tools for the "replace whole folder" action.
	/// </summary>
	public static int ApplyDirectory(BundledGGPK ggpk, string contentPath, LibBundle3.Nodes.ITreeNode node, string directoryPath) {
		if (ggpk.Root["Bundles2"] is not DirectoryRecord bundles2 || bundles2["_.index.bin"] is not LibGGPK3.Records.FileRecord indexRecord)
			throw new FileNotFoundException($"Cannot find embedded Bundles2/_.index.bin in: {contentPath}");
		var transaction = BeginTransaction(contentPath, GetLooseBundlesDirectory(contentPath), indexRecord);
		try {
			var count = BundleIndex.Replace(node, directoryPath, saveIndex: false);
			ggpk.Index.Save();
			Complete(transaction, indexRecord);
			return count;
		} catch {
			Rollback(ggpk, transaction, indexRecord);
			throw;
		}
	}

	/// <summary>
	/// Applies a single file replacement (by its absolute path in the bundle index) as its own
	/// official loose-bundle patch transaction. Used by UI tools that replace one file at a time.
	/// </summary>
	public static void ApplyFile(BundledGGPK ggpk, string contentPath, string targetPath, ReadOnlySpan<byte> newContent) =>
		ApplyFiles(ggpk, contentPath, [(targetPath, newContent.ToArray())]);

	public static void Restore(string contentPath) {
		var state = OfficialLooseBundlePatchState.Load(contentPath)
			?? throw new FileNotFoundException($"No official loose-bundle patch state exists for: {contentPath}");
		var original = File.ReadAllBytes(state.IndexBackupPath);
		using var ggpk = new GGPK(contentPath);
		if (!ggpk.Root.TryFindNode("Bundles2/_.index.bin", out var node) || node is not FileRecord indexRecord)
			throw new FileNotFoundException($"Cannot find embedded Bundles2/_.index.bin in: {contentPath}");
		var currentHash = Convert.ToHexString(SHA256.HashData(indexRecord.Read()));
		if (!currentHash.Equals(state.PatchedIndexSha256, StringComparison.OrdinalIgnoreCase))
			throw new OfficialLooseBundlePatchOutdatedException("The embedded index changed since this patch was applied. The game may have updated; verify/restore the game, or call OfficialLooseBundlePatch.DiscardState() to clear the stale patch records, before removing loose files.");
		RestorePreExistingFiles(state);
		indexRecord.Write(original, indexRecord.Hash);
		foreach (var file in state.LooseFiles) {
			if (File.Exists(file))
				File.Delete(file);
		}
		CleanupCustomDirectory(state.ContentPath);
		state.DeleteState();
	}

	private static void RestorePreExistingFiles(OfficialLooseBundlePatchState state) {
		foreach (var (file, hash) in state.PreExistingFiles) {
			ValidateStateBundlePath(state.ContentPath, file);
			if (!File.Exists(file) || !Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).Equals(hash, StringComparison.OrdinalIgnoreCase)) {
				var backup = state.PreExistingBackupPaths.TryGetValue(file, out var saved) ? saved
					: Path.Combine(Path.GetDirectoryName(state.IndexBackupPath)!, "pre-existing", Path.GetRelativePath(GetCustomBundleDirectory(state.ContentPath), file));
				if (!File.Exists(backup))
					throw new FileNotFoundException($"Backup for pre-existing loose bundle was not found: {backup}");
				Directory.CreateDirectory(Path.GetDirectoryName(file)!);
				File.Copy(backup, file, true);
			}
		}
	}

	/// <summary>
	/// Drops the stale patch records (loose bundle files + state) WITHOUT touching the current
	/// embedded index. Use this instead of <see cref="Restore"/> when the embedded index has
	/// changed since the patch was applied (e.g. the game updated) and <see cref="Restore"/>
	/// refuses with <see cref="OfficialLooseBundlePatchOutdatedException"/>. Never writes the old
	/// index back.
	/// </summary>
	public static void DiscardState(string contentPath) {
		var state = OfficialLooseBundlePatchState.Load(contentPath)
			?? throw new FileNotFoundException($"No official loose-bundle patch state exists for: {contentPath}");
		RestorePreExistingFiles(state);
		foreach (var file in state.LooseFiles) {
			if (File.Exists(file))
				File.Delete(file);
		}
		CleanupCustomDirectory(state.ContentPath);
		state.DeleteState();
	}
}
