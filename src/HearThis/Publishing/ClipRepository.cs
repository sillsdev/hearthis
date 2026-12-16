// --------------------------------------------------------------------------------------------
#region // Copyright (c) 2011-2026, SIL Global.
// <copyright from='2011' to='2026' company='SIL Global'>
//		Copyright (c) 2011-2026, SIL Global.
//
//		Distributable under the terms of the MIT License (https://sil.mit-license.org/)
// </copyright>
#endregion
// --------------------------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using DesktopAnalytics;
using L10NSharp;
using SIL.CommandLineProcessing;
using SIL.IO;
using SIL.Extensions;
using SIL.Progress;
using SIL.Reporting;
using HearThis.Properties;
using HearThis.Script;
using NAudio.Wave;
using static System.Int32;
using static System.IO.Path;
using static System.String;
using static HearThis.Program;
using static HearThis.Script.ParatextScriptProvider;
using static System.IO.Directory;
using static SIL.Media.FFmpegRunner;

namespace HearThis.Publishing
{
	/// <summary>
	/// Each script block is recorded and each clip stored as its own file.  This class manages that collection of files.
	/// </summary>
	public static class ClipRepository
	{
		internal const string kSkipFileExtension = "skip";
		internal const string kBackupFileExtension = "bak";

		// Deterministic, well-known scratch-folder paths, keyed by project (not unique per run).
		// A given project always gets the same paths across runs, which matters for crash
		// resilience -- see PublishAllChapters's use of PreparedChaptersFolder for why. Keying
		// them by project keeps two different projects publishing concurrently from colliding in
		// the same folders. A null projectName (callers with no project context, e.g.
		// RecordInPartsDlg) yields a bare %TEMP%\<name> path.
		private static string GetScratchFolder(string projectName, string subfolderName) =>
			projectName == null
				? Combine(GetTempPath(), subfolderName)
				: Combine(GetTempPath(), "HearThis_" + projectName, subfolderName);

		internal static string PreparedChaptersFolder(string projectName) => GetScratchFolder(projectName, "prepared_chapters");
		// Shared by ClipRepository.MergeAudioFiles's per-clip noise reduction/pause work and
		// PublishingMethodBase's whole-chapter noise reduction/volume normalization. Safe for
		// both to share: within one project's run, Pass 2 (MergeAudioFiles) always finishes
		// before Pass 3 (PrepareChapterAudio/FinalizeChapterAudio) begins, and both clear the
		// folder's contents before use.
		internal static string AudioProcessingFolder(string projectName) => GetScratchFolder(projectName, "audio_processing");
		internal static string MeasureSilenceFolder(string projectName) => GetScratchFolder(projectName, "measure_silence");
		internal static string WorkingCopiesFolder(string projectName) => GetScratchFolder(projectName, "working_copies");

		/// <summary>
		/// Whether the configured noise-reduction mode is double-pass rather than single-pass.
		/// Double-pass applies noise reduction to each clip individually, then again to the
		/// whole chapter after joining them. Single-pass applies it only to the whole chapter.
		/// This is just an indication of which mode is set, not whether noise reduction is
		/// actually currently enabled.
		/// </summary>
		/// <remarks>
		/// Double-pass is the deliberate default: an objective A/B comparison (ffmpeg astats
		/// noise-floor measurements, both on real recordings and on recordings with synthetic
		/// noise added) showed double-pass consistently yields a several-dB-lower noise floor
		/// than single-pass. When pause normalization is also enabled, single-pass needs that
		/// same per-clip work anyway (to measure silence accurately), so double-pass's extra
		/// quality comes free in that case.
		/// Based on this testing, and in order to keep the UI simple, there is no way to enable
		/// single-pass noise reduction except by setting the SINGLE_PASS_NOISE_REDUCTION
		/// environment variable to "yes" or "true". This is re-read on every access (not cached),
		/// so a re-export with a different setting produces the immediate effect. This toggle is
		/// kept intentionally because of the concern that double-pass noise reduction could turn
		/// out to be too aggressive in some cases, and we wanted to retain the ability to quickly
		/// field-test the alternative. If real field use shows that it is warranted, we could
		/// change the default behavior and/or offer a basic-vs-aggressive noise reduction choice
		/// directly in the UI.
		/// </remarks>
		internal const string kSinglePassNoiseReductionEnvVar = "SINGLE_PASS_NOISE_REDUCTION";

		internal static bool NoiseReductionModeIsDoublePass
		{
			get
			{
				var setting = Environment.GetEnvironmentVariable(kSinglePassNoiseReductionEnvVar);
				var singlePassRequested = string.Equals(setting, "yes", StringComparison.OrdinalIgnoreCase) ||
					string.Equals(setting, "true", StringComparison.OrdinalIgnoreCase);
				return !singlePassRequested;
			}
		}

		/// <summary>
		/// The ffmpeg.exe path, set up lazily on first use. Normally this is set eagerly as a
		/// side effect of constructing a <see cref="PublishingMethodBase"/> subclass (the normal
		/// publish flow), but every ffmpeg-invoking helper in this class goes through this
		/// property instead of referencing <see cref="FFmpegLocation"/> directly, so a caller that
		/// uses one of them outside of the normal publish flow (e.g., a test) gets a valid
		/// location.
		/// </summary>
		private static string FFmpegExePath
		{
			get
			{
				if (IsNullOrEmpty(FFmpegLocation))
					FFmpegLocation = FileLocationUtilities.GetFileDistributedWithApplication("FFmpeg", "ffmpeg.exe");
				return FFmpegLocation;
			}
		}

		#region Retrieval and Deletion methods

		/// <summary>
		/// Gets the path to the indicated line. If a script provider is provided that implements
		/// IActorCharacterProvider and there is a current character, lineNumber is relative to the
		/// lines for that character.
		/// </summary>
		/// <param name="projectName">Paratext short name, text Release Bundle project name
		/// (language code + underscore + internal name), or multi-voice recording project
		/// name (with GUID)</param>
		/// <param name="bookName">English Scripture book name (spelled out)</param>
		/// <param name="chapterNumber">1-based (0 represents the introduction)</param>
		/// <param name="lineNumber">0-based (does not necessarily/typically correspond to verse
		/// numbers). When called for a project that uses a filtered set of blocks, this should
		/// be the filtered/apparent block number. In this case, the scriptProvider MUST be
		/// supplied in order for this to be translated into a real (persisted) block number.
		/// </param>
		/// <param name="scriptProvider">Used to translate a filtered/apparent block number
		/// into a real (persisted) block number. Optional if project does not use a script that
		/// involves this kind of filtering.</param>
		/// <returns>The actual file name of the .wav file, with fully-qualified path.</returns>
		public static string GetPathToLineRecording(string projectName, string bookName,
			int chapterNumber, int lineNumber, IScriptProvider scriptProvider = null)
		{
			return GetClipFileInfo(projectName, bookName, chapterNumber, lineNumber, scriptProvider, out _);
		}

		public static DateTime GetActualCreationTimeOfLineRecording(string projectName, string bookName,
			int chapterNumber, int lineNumber, IScriptProvider scriptProvider = null)
		{
			return new FileInfo(GetPathToLineRecording(projectName, bookName,
				chapterNumber, lineNumber, scriptProvider)).CreationTime;
		}

		public static DateTime GetActualClipBackupRecordingTime(string projectName, string bookName,
			int chapterNumber, int lineNumber, IScriptProvider scriptProvider = null)
		{
			return new FileInfo(GetPathToBackup(projectName, bookName,
				chapterNumber, lineNumber, scriptProvider)).CreationTime;
		}

		public static bool SkipFileExists(string projectName, string bookName,
			int chapterNumber, int fileNumber)
		{
			var chapter = GetChapterFolder(projectName, bookName, chapterNumber);
			return File.Exists(Combine(chapter, fileNumber + $".{kSkipFileExtension}"));
		}

		/// <summary>
		/// Gets the path to the indicated line. If a script provider is provided that implements
		/// IActorCharacterProvider and there is a current character, lineNumber is relative to the
		/// lines for that character.
		/// </summary>
		/// <param name="projectName">Paratext short name, text Release Bundle project name
		/// (language code + underscore + internal name), or multi-voice recording project
		/// name (with GUID)</param>
		/// <param name="bookName">English Scripture book name (spelled out)</param>
		/// <param name="chapterNumber">1-based (0 represents the introduction)</param>
		/// <param name="lineNumber">0-based (does not necessarily/typically correspond to verse
		/// numbers). When called for a project that uses a filtered set of blocks, this should
		/// be the filtered/apparent block number. In this case, the scriptProvider MUST be
		/// supplied in order for this to be translated into a real (persisted) block number.
		/// </param>
		/// <param name="scriptProvider">Used to translate a filtered/apparent block number
		/// into a real (persisted) block number. Optional if project does not use a script that
		/// involves this kind of filtering.</param>
		/// <returns>An object representing the clip file</returns>
		public static IClipFile GetClipFile(string projectName, string bookName, int chapterNumber,
			int lineNumber, IScriptProvider scriptProvider = null)
		{
			var filePath = GetClipFileInfo(projectName, bookName, chapterNumber, lineNumber, scriptProvider, out var fileNumber);
			return new BlockClipOrSkipFile(filePath, fileNumber);
		}

		private static string GetClipFileInfo(string projectName, string bookName,
			int chapterNumber, int lineNumber, IScriptProvider scriptProvider, out int fileNumber)
		{
			var chapter = GetChapterFolder(projectName, bookName, chapterNumber);
			fileNumber = GetRealLineNumber(bookName, chapterNumber, lineNumber, scriptProvider);
			return Combine(chapter, fileNumber + ".wav");
		}

		public static string GetPathToLineRecordingUnfiltered(string projectName, string bookName, int chapterNumber, int lineNumber)
		{
			// Not passing a script provider means that line number won't get adjusted.
			return GetPathToLineRecording(projectName, bookName, chapterNumber, lineNumber);
		}

		// When HearThis is filtering by character, generally it pretends the only blocks a chapter has are the ones that
		// character is supposed to record. However, the clip file has to use the real block number (actually one less
		// than the number recorded in the block) so that clips from different characters don't overwrite each other.
		// This routine converts from a possibly-filtered block number address to a real one.
		private static int GetRealLineNumber(string bookName, int chapterNumber, int lineNumber, IScriptProvider scriptProvider)
		{
			var adjustedLineNumber = lineNumber;
			if (scriptProvider != null)
			{
				var bookNumber = scriptProvider.VersificationInfo.GetBookNumber(bookName);
				// We do sometimes find ourselves in an unrecorded chapter asking for the path to block 0.
				// That will crash GetBlock, so check.
				if (scriptProvider.GetScriptBlockCount(bookNumber, chapterNumber) > lineNumber)
				{
					var block = scriptProvider.GetBlock(bookNumber, chapterNumber, lineNumber);
					adjustedLineNumber = block.Number - 1;
				}
			}
			return adjustedLineNumber;
		}

		/// <summary>
		/// See whether we have the specified clip. If a `scriptProvider` is passed which
		/// implements `IActorCharacterProvider`, and it has a current character,
		/// `lineNumber` is relative to the lines for that character.
		/// </summary>
		public static bool HasClip(string projectName, string bookName, int chapterNumber, int lineNumber, IScriptProvider scriptProvider = null)
		{
			var path = GetPathToLineRecording(projectName, bookName, chapterNumber, lineNumber, scriptProvider);
			return File.Exists(path);
		}

		public static bool HasClipUnfiltered(string projectName, string bookName, int chapterNumber, int lineNumber)
		{
			// Not passing a script provider ensures that the line number won't get adjusted.
			return HasClip(projectName, bookName, chapterNumber, lineNumber);
		}

		/// <summary>
		/// Gets the path to the backup file for the indicated line.
		/// </summary>
		/// <param name="projectName">Paratext short name, text Release Bundle project name
		/// (language code + underscore + internal name), or multi-voice recording project
		/// name (with GUID)</param>
		/// <param name="bookName">English Scripture book name (spelled out)</param>
		/// <param name="chapterNumber">1-based (0 represents the introduction)</param>
		/// <param name="lineNumber">0-based (does not necessarily/typically correspond to verse
		/// numbers).</param>
		/// <param name="scriptProvider">Used to translate a filtered/apparent block number
		/// into a real (persisted) block number. Optional if project does not use a script that
		/// involves this kind of filtering.</param>
		/// <returns>The actual file name of the backup file, with fully-qualified path.</returns>
		public static string GetPathToBackup(string projectName, string bookName,
			int chapterNumber, int lineNumber, IScriptProvider scriptProvider = null)
		{
			return ChangeExtension(GetPathToLineRecording(projectName, bookName,
				chapterNumber, lineNumber, scriptProvider), kBackupFileExtension);
		}

		public static bool HasBackupFile(string projectName, string book, int chapter, int line) =>
			File.Exists(GetPathToBackup(projectName, book, chapter, line));

		public static string GetChapterFolder(string projectName, string bookName, int chapterNumber)
		{
			var book = GetBookFolder(projectName, bookName);
			var chapter = Utils.CreateDirectory(book, chapterNumber.ToString());
			return chapter;
		}

		private static string GetBookFolder(string projectName, string bookName)
		{
			var project = GetProjectFolder(projectName);
			var book = Utils.CreateDirectory(project, bookName.Trim());
			return book;
		}

		public static string GetProjectFolder(string projectName)
		{
			return GetApplicationDataFolder(projectName);
		}

		public static int GetCountOfRecordingsInFolder(string path, IScriptProvider scriptProvider)
		{
			if (!Exists(path))
				return 0;
			var provider = scriptProvider as IActorCharacterProvider;
			var soundFilesInFolder = GetSoundFilesInFolder(path);
			if (provider == null)
				return soundFilesInFolder.Length;
			if (!TryParse(GetFileName(path), out var chapter))
				return 0; // Probably a copy of a folder made for "backup" purposes - don't count it. (Note: Current production code can't hit this, but since this is a public method, we'll play it safe.)
			var bookName = GetFileName(GetDirectoryName(path));
			int book = scriptProvider.VersificationInfo.GetBookNumber(bookName);
			return soundFilesInFolder.Count(f =>
			{
				if (!TryParse(GetFileNameWithoutExtension(f), out var lineNo0Based))
					return false; // don't count files whose names don't parse as numbers
				return provider.IsBlockInCharacter(book, chapter, lineNo0Based);
			});
		}

		/// <summary>
		/// Checks to see whether the given file is not a valid WAV file. If it isn't, and
		/// <paramref name="deleteIfInvalid"/> is true, it deletes it.
		/// </summary>
		/// <returns><c>true</c> if the file was invalid (or -- if progress is set -- if it is
		/// missing); <c>false</c>, otherwise.</returns>
		public static bool IsInvalidClipFile(string filename, IProgress progress = null,
			bool deleteIfInvalid = true)
		{
			if (IsNullOrEmpty(filename))
				throw new ArgumentNullException(nameof(filename));

			if (!File.Exists(filename))
			{
				if (progress == null)
				{
					throw new FileNotFoundException(
						$"Cannot check validity of nonexistent file: {filename}", filename);
				}

				// This happened during an operation (e.g., publishing) that is likely processing
				// lots of files and therefore could be using a collection of files that no longer
				// matches what is on disk. Though unexpected, perhaps the user or some other
				// clean-up process already got rid of this file. We were just going to delete it
				// if it was invalid anyway, so let's just log the oddity and report it as though
				// we deleted it.
				progress.WriteWarning(LocalizationManager.GetString(
					"ClipRepository.ClipNoLongerExistsWarning",
					"Attempted to check validity of nonexistent file: {0}"), filename);
				Analytics.Track("Clip not found while publishing", new Dictionary<string, string>
				{
					{"filename", filename}
				});
				return true;
			}

			try
			{
				using (var _ = new WaveFileReader(filename))
					return false;
			}
			catch (Exception e)
			{
				var msg = Format(LocalizationManager.GetString("ClipRepository.InvalidClip",
					"Invalid WAV file {0}\r\n{1}\r\n{2} will attempt to delete it.",
					"Param 0: WAV file name; " +
					"Param 1: Error message; " +
					"Param 2: \"HearThis\" (product name)"),
					filename, e.Message, kProduct);
				Logger.WriteEvent(msg);
				progress?.WriteError(msg);
			}

			if (deleteIfInvalid)
			{
				try
				{
					RobustFile.Delete(filename);
				}
				catch (Exception e)
				{
					var msg = Format(LocalizationManager.GetString("ClipRepository.DeleteInvalidClipProblem",
							"Failed to delete invalid WAV file: {0}", "Param 0: WAV file name."), filename);

					Console.WriteLine(msg);

					if (progress == null)
					{
						ErrorReport.ReportNonFatalExceptionWithMessage(e, msg);
					}
					else
					{
						progress.WriteException(e);
						progress.WriteError(msg);
						throw;
					}
				}
			}

			return true;
		}

		private static IEnumerable<string> GetNumericDirectories(string path)
		{
			if (Exists(path))
				return GetDirectories(path).Where(dir => TryParse(GetFileName(dir), out int _));
			throw new DirectoryNotFoundException($"GetNumericDirectories called with invalid path: {path}");
		}

		public static int GetCountOfRecordingsForBook(string projectName, string name, IScriptProvider scriptProvider)
		{
			var path = GetBookFolder(projectName, name);
			if (!Exists(path))
				return 0;
			return GetNumericDirectories(path).Sum(directory => GetCountOfRecordingsInFolder(directory, scriptProvider));
		}

		public static bool HasRecordingsForProject(string projectName)
		{
			return GetDirectories(GetApplicationDataFolder(projectName))
				.Any(bookDirectory => GetNumericDirectories(bookDirectory).Any(chDirectory => GetSoundFilesInFolder(chDirectory).Length > 0));
		}

		// line number is not character-filtered.
		public static bool DeleteLineRecording(string projectName, string bookName, int chapterNumber, int lineNumber)
		{
			// just being careful...
			if (HasClipUnfiltered(projectName, bookName, chapterNumber, lineNumber))
			{
				return DeleteClipWithBackup(
					GetPathToLineRecordingUnfiltered(projectName, bookName, chapterNumber, lineNumber));
			}
			return false;
		}

		/// <summary>
		/// Deletes a WAV file that is beyond the extent of the known blocks
		/// for the script.
		/// </summary>
		/// <param name="countOfKnownBlocks">The known number of real blocks in this chapter
		/// (from the scriptProvider)</param>
		/// <param name="projectName">Name of the project</param>
		/// <param name="bookName">English name of the Scripture book</param>
		/// <param name="chapterNumber">Chapter number (0 indicates intro)</param>
		/// <param name="iExtraClip">0-based index into the excess books. Typically, this will
		/// be one less than the number of the file to be deleted, but in cases where there are
		/// "holes" in the excess files (i.e., they are not contiguous), it will not be.</param>
		/// <returns>If successful, returns the number of the wav file that was deleted;
		/// otherwise -1.</returns>
		public static int DeleteExtraRecording(int countOfKnownBlocks, string projectName,
			string bookName, int chapterNumber, int iExtraClip)
		{
			var list = GetAllExcessClipFiles(countOfKnownBlocks, projectName,
				bookName,chapterNumber).ToList();
			if (iExtraClip >= list.Count || iExtraClip < 0)
				throw new ArgumentOutOfRangeException(nameof(iExtraClip), iExtraClip,
					$"{bookName} {chapterNumber} has {list.Count} extra clips.");

			var path = list[iExtraClip];
			return DeleteClipWithBackup(path) ? Parse(GetFileNameWithoutExtension(path)): -1;
		}

		public static int GetAdjustedIndexForExtraRecordingBasedOnDeletedClips(
			IReadOnlyList<ExtraRecordingInfo> extraRecordings, int index)
		{
			return index - extraRecordings.Select(er => er.ClipFile).Count(f => !File.Exists(f));
		}

		private static bool DeleteClipWithBackup(string path)
		{
			var backupPath = ChangeExtension(path, kBackupFileExtension);
			try
			{
				RobustFile.Move(path, backupPath, true);
				return true;
			}
			catch (IOException err)
			{
				ErrorReport.NotifyUserOfProblem(err,
					Format(LocalizationManager.GetString("ClipRepository.DeleteClipProblem",
						"HearThis was unable to delete this clip. File may be locked. Restarting HearThis might solve this problem. File: {0}"), path));
				return false;
			}
		}

		// line number is not character-filtered.
		public static bool UndeleteLineRecording(string projectName, BookInfo book,
			ChapterInfo chapterInfo, int lineNumber)
		{
			var bookName = book.Name;
			int chapterNumber = chapterInfo.ChapterNumber1Based;
			if (HasClipUnfiltered(projectName, bookName, chapterNumber, lineNumber))
				return false; // At least for now, do not allow overwriting current clip.

			var path = GetPathToLineRecordingUnfiltered(projectName, bookName, chapterNumber, lineNumber);
			var backupPath = ChangeExtension(path, kBackupFileExtension);

			var deletedScriptLine = book.GetUnfilteredBlock(chapterNumber, lineNumber);
			try
			{
				RobustFile.Move(backupPath, path);
				chapterInfo.OnClipUndeleted(deletedScriptLine);
				return true;
			}
			catch (Exception e)
			{
				if (deletedScriptLine != null &&
				    (e is FileNotFoundException || e is InvalidFileException))
				{
					chapterInfo.DeletedRecordings.Remove(deletedScriptLine);
					chapterInfo.Save();
				}

				throw;
			}
		}

		/// <summary>
		/// Class representing a (WAV) file that stores either a recorded audio clip or a "skip"
		/// file corresponding to a block in the script. Note: a "skip" file indicates the user
		/// decided not to record the corresponding block.
		/// </summary>
		private class BlockClipOrSkipFile : IClipFile
		{
			public string FilePath { get; private set; }
			public int Number { get; private set; }
			private FileInfo _fileInfo;

			/// <summary>
			/// Constructor
			/// </summary>
			/// <param name="filePath">The actual file name of the .wav or .skip file, with
			/// fully-qualified path.</param>
			/// <param name="fileNumber">The numeric value corresponding to the file name.
			/// This is a 0-based block number. (Note: the Block/Line numbers displayed to
			/// the user and stored in the chapter info files are 1-based.)</param>
			public BlockClipOrSkipFile(string filePath, int fileNumber)
			{
				FilePath = filePath;
				Number = fileNumber;
			}

			public void Delete()
			{
				RobustFile.Delete(FilePath);
				FilePath = null;
				Number = MinValue;
				_fileInfo = null;
			}

			/// <summary>
			/// Shift file the specified number of block positions. Caller is responsible for
			/// ensuring that the destination position is free of a conflicting clip or skip
			/// file.
			/// </summary>
			/// <param name="positions">The number of positions forward (positive) or backward
			/// (negative) to move the file</param>
			public void ShiftPosition(int positions)
			{
				var destPath = GetIntendedDestinationPath(positions);
				// This intentionally does NOT overwrite. It will fail if caller attempts to
				// move a clip or skip file to a destination file that exists.
				RobustFile.Move(FilePath, destPath);
				try
				{
					// If there is a backup file in the dest position, attempt to clean it up.
					RobustFile.Delete(ChangeExtension(destPath, kBackupFileExtension));
				}
				catch (Exception e)
				{
					// Oh, well. We tried.
					Console.WriteLine(e);
				}
				FilePath = destPath;
				Number += positions;
				_fileInfo = null;
			}

			public string GetIntendedDestinationPath(int positions) =>
				Combine(Directory, ChangeExtension((Number + positions).ToString(), Extension));

			private FileInfo FileInfo => _fileInfo ?? (_fileInfo = new FileInfo(FilePath));

			public DateTime LastWriteTimeUtc  => FileInfo.LastWriteTimeUtc;

			private string Directory
			{
				get
				{
					var directory = GetDirectoryName(FilePath);
					if (directory == null)
						throw new ArgumentException($"ClipOrSkipFile created using a filename that is not valid: {FilePath}");
					return GetDirectoryName(FilePath);
				}
			}

			private string Extension => GetExtension(FilePath);
		}

		private class BlockClipOrSkipFileComparer : IComparer<BlockClipOrSkipFile>
		{
			private readonly int _direction;

			public BlockClipOrSkipFileComparer(bool ascending)
			{
				_direction = ascending ? 1 : -1;
			}

			public int Compare(BlockClipOrSkipFile x, BlockClipOrSkipFile y)
			{
				if (ReferenceEquals(x, y))
					return 0;
				if (ReferenceEquals(null, y))
					return 1 * _direction;
				if (ReferenceEquals(null, x))
					return -1 * _direction;
				return x.Number.CompareTo(y.Number) * _direction;
			}
		}

		private static IEnumerable<BlockClipOrSkipFile> AllClipAndSkipFiles(string projectName, string bookName, int chapterNumber1Based)
		{
			foreach (var file in FilesInChapterFolder(projectName, bookName, chapterNumber1Based))
			{
				var extension = GetExtension(file);
				if ((extension == ".wav" || extension == ".skip") &&
					TryParse(GetFileNameWithoutExtension(file), out var lineNumberForFile))
					yield return new BlockClipOrSkipFile(file, lineNumberForFile);
			}
		}

		private static IEnumerable<string> FilesInChapterFolder(string projectName, string bookName, int chapterNumber1Based)
			=> GetFiles(GetChapterFolder(projectName, bookName, chapterNumber1Based));

		/// <summary>
		/// lineNumber is unfiltered
		/// </summary>
		public static void DeleteAllClipsAfterLine(string projectName, string bookName, ChapterInfo chapter, int lineNumber)
		{
			foreach (var file in AllClipAndSkipFiles(projectName, bookName, chapter.ChapterNumber1Based))
			{
				if (file.Number > lineNumber)
					file.Delete();
			}

			// Saving has a side effect of removing any orphaned (not corresponding to a WAV file)
			// recording info entries beyond the last known block.
			chapter.Save();
		}

		public static void BackUpRecordingForSkippedLine(string projectName, string bookName, int chapterNumber1Based, int block, IScriptProvider scriptProvider = null)
		{
			var recordingPath = GetPathToLineRecording(projectName, bookName, chapterNumber1Based, block, scriptProvider);
			if (File.Exists(recordingPath))
				RobustFile.Move(recordingPath, ChangeExtension(recordingPath, kSkipFileExtension), true);
		}

		/// <summary>
		/// This restores a clip from a skip file. Use UndeleteLineRecording to
		/// restore from a backup file.
		/// </summary>
		/// <param name="projectName">Paratext short name, text Release Bundle project name
		/// (language code + underscore + internal name), or multi-voice recording project
		/// name (with GUID)</param>
		/// <param name="bookName">English Scripture book name (spelled out)</param>
		/// <param name="chapterNumber1Based">1-based (0 represents the introduction)</param>
		/// <param name="lineNumber">0-based (does not necessarily/typically correspond to verse
		/// numbers). When called for a project that uses a filtered set of blocks, this should
		/// be the filtered/apparent block number. In this case, the scriptProvider MUST be
		/// supplied in order for this to be translated into a real (persisted) block number.
		/// </param>
		/// <param name="scriptProvider">Used to translate a filtered/apparent block number
		/// into a real (persisted) block number. Optional if project does not use a script that
		/// involves this kind of filtering.</param>
		/// <returns>Flag indicating whether the backed up clip was restored.</returns>
		public static bool RestoreBackedUpClip(string projectName, string bookName,
			int chapterNumber1Based, int lineNumber, IScriptProvider scriptProvider = null)
		{
			var recordingPath = GetPathToLineRecording(projectName, bookName, chapterNumber1Based,
				lineNumber, scriptProvider);
			var skipPath = ChangeExtension(recordingPath, kSkipFileExtension);
			if (File.Exists(skipPath))
			{
				if (File.Exists(recordingPath))
				{
					// HT-465: This should never happen, but apparently can. I have not found a way
					// to reproduce it, and I'm not 100% sure what to do when it happens, but I
					// think it makes sense to keep the newer file, back up the older one, tell the
					// user something is wrong and ask them to report it, so I can try to gather
					// information that might enable me to fix it.
					var skipWriteTime = new FileInfo(skipPath).LastWriteTimeUtc;
					var clipWriteTime = new FileInfo(recordingPath).LastWriteTimeUtc;
					var details = new Dictionary<string, string>
					{
						["recordingPath"] = recordingPath,
						["skipWriteTime"] = skipWriteTime.ToISO8601TimeFormatWithUTCString(),
						["clipWriteTime"] = clipWriteTime.ToISO8601TimeFormatWithUTCString()
					};
					Analytics.Track("BothSkipAndClipExist", details);

					bool filesAreIdentical;
					try
					{
						filesAreIdentical = RobustFile.ReadAllBytes(skipPath).AreByteArraysEqual(RobustFile.ReadAllBytes(recordingPath));
					}
					catch // Arg! Now what? Probably unlikely that the files are identical.
					{
						filesAreIdentical = false;
					}

					if (filesAreIdentical)
					{
						RobustFile.Delete(skipPath);
						return false;
					}

					var msg = Format(LocalizationManager.GetString("ClipRepository.BothSkipAndClipExist",
						"{0} found an existing clip for a block that was marked as being skipped.",
							"Low-priority for localization. Param 0: \"HearThis\" (product name)"), kProduct);

					if (skipWriteTime.CompareTo(clipWriteTime) > 0)
					{
						// Skip file is newer. Back up existing clip and replace it with the restored skip file.
						var backedUpClipFile = ChangeExtension(recordingPath, "oldclip.wav");
						RobustFile.Delete(backedUpClipFile); // Unlikely to exist, but just in case.
						RobustFile.Move(recordingPath, backedUpClipFile);
						ErrorReport.ReportNonFatalMessageWithStackTrace(msg + " " +
							Format(LocalizationManager.GetString("ClipRepository.SkipFileIsNewer",
							"Because the skip file is newer, that file is replacing the existing" +
							" clip, but the other version is being kept as {0}",
							"Low-priority for localization. Param 0: file name"), backedUpClipFile));
					}
					else
					{
						// Recording is newer (or exactly the same, though that's probably impossible). Back up
						// skip file.
						var backedUpSkipFile = skipPath + "old.wav";
						RobustFile.Delete(backedUpSkipFile); // Unlikely to exist, but just in case.
						RobustFile.Move(skipPath, backedUpSkipFile);
						ErrorReport.ReportNonFatalMessageWithStackTrace(msg + " " +
							Format(LocalizationManager.GetString("ClipRepository.SkipFileIsNewer",
								"Because the existing clip is newer, that file is being kept, " +
								"but the other version is being kept as {0}",
								"Low-priority for localization. Param 0: file name"), backedUpSkipFile));
						return false;
					}
				}
				RobustFile.Move(skipPath, recordingPath);
				return true;
			}
			return false;
		}

		/// <summary>
		/// Shifts the requested clip files and adjusts the Number of their corresponding
		/// ChapterInfo records (if they exist)
		/// </summary>
		/// <param name="projectName">The name of the HearThis project</param>
		/// <param name="bookName">The English (short) name of the Scripture book</param>
		/// <param name="chapterNumber1Based">The chapter (0 => intro)</param>
		/// <param name="iBlock">The 0-based index of the first clip to shift (corresponds
		/// to the actual number/name of the file)</param>
		/// <param name="blockCount">The number of clips to shift. (Assuming caller wants to
		/// shift a contiguous run of clips, caller is responsible for ensuring that there are
		/// no gaps in the existing sequence of clips. (Gaps are not counted as clips.) If
		/// this number is greater than the number of existing clips starting from
		/// <see cref="iBlock"/>, all the remaining clips will be shifted. This might include
		/// clips that are "extras" (beyond the clips accounted for by the source text).</param>
		/// <param name="offset">The number of positions to shift clips forward (positive) or
		/// backward (negative). A value of 0 is not an error, but it results in no change.</param>
		/// <param name="getRecordingInfo">A function to get the recording information for the
		/// chapter specified by <see cref="chapterNumber1Based"/>.</param>
		/// <returns>A result indicating the actual number of clips that were attempted to be
		/// shifted, the number successfully shifted and any error that occurred. Note that the
		/// number attempted will typically be <see cref="blockCount"/> but can be less if the
		/// caller requested to shift more clips than were present.</returns>
		public static ClipShiftingResult ShiftClips(string projectName,
			string bookName, int chapterNumber1Based, int iBlock, int blockCount, int offset,
			Func<ChapterRecordingInfoBase> getRecordingInfo)
		{
			if (offset == 0) // meaningless
				return new ClipShiftingResult(0);
			return ShiftClips(projectName, bookName, chapterNumber1Based, iBlock, offset,
				getRecordingInfo, blockCount);
		}

		// HT-376: Unfortunately, HT v. 2.0.3 introduced a change whereby the numbering of
		// existing clips could be out of sync with the data, so any chapter with one of the
		// new default SkippedParagraphStyles that has not had anything recorded since the
		// migration to that version needs to have clips shifted forward to account for the
		// new blocks (even though they are most likely skipped). (Any chapter where the user
		// has recorded something since the migration to that version could also be affected,
		// but the user will have to migrate it manually -- unless ALL the clips in that
		// chapter were recorded after the migration -- because we can't know which clips
		// might need to be moved.) If a "default" cutoff date is specified, then we can
		// safely migrate any affected chapters. If this returns false, it indicates that this
		// chapter might require manual cleanup.
		public static bool ShiftClipsAtOrAfterBlockIfAllClipsAreBeforeDate(string projectName,
			string bookName, int chapterNumber1Based, int iBlock, DateTime cutoff,
			Func<ChapterRecordingInfoBase> getRecordingInfo)
		{
			var result = ShiftClips(projectName, bookName, chapterNumber1Based, iBlock, 1,
				getRecordingInfo, cutoff:cutoff, preserveModifiedTime:true);
			if (result.Error != null)
				throw result.Error;
			return result.Attempted == result.SuccessfulMoves;
		}

		public static IEnumerable<string> GetAllExcessClipFiles(int countOfKnownSegments,
			string projectName, string bookName, int chapterNumber)
		{
			var dictionary = new SortedDictionary<int, string>();
			foreach (var file in FilesInChapterFolder(projectName, bookName, chapterNumber))
			{
				var extension = GetExtension(file);
				if (extension == ".wav" &&
					TryParse(GetFileNameWithoutExtension(file), out var lineNumberForFile) &&
					lineNumberForFile >= countOfKnownSegments)
				{
					dictionary[lineNumberForFile] = file;
				}
			}

			return dictionary.Values;
		}

		private static ClipShiftingResult ShiftClips(string projectName, string bookName, int chapterNumber,
			int iStartBlock, int offset, Func<ChapterRecordingInfoBase> getRecordingInfo,
			int blockCount = MaxValue, DateTime cutoff = default, bool preserveModifiedTime = false)
		{
			Debug.Assert(offset != 0);
			ClipShiftingResult result = null;
			try
			{
				var allFilesAfterBlock = AllClipAndSkipFiles(projectName, bookName, chapterNumber)
					.Where(f => f.Number >= iStartBlock).ToArray();
				if (allFilesAfterBlock.Length == 0)
					return new ClipShiftingResult(0);
				if (cutoff != default && allFilesAfterBlock.Any(f => f.LastWriteTimeUtc >= cutoff))
					return new ClipShiftingResult(allFilesAfterBlock.All(f => f.LastWriteTimeUtc >= cutoff) ? 0 : allFilesAfterBlock.Length);

				BlockClipOrSkipFile[] filesToShift;
				if (blockCount >= allFilesAfterBlock.Length)
				{
					// We have to move them in the correct order to avoid clobbering the next one.
					allFilesAfterBlock.Sort(new BlockClipOrSkipFileComparer(offset < 0));
					filesToShift = allFilesAfterBlock;
				}
				else
				{
					// We first have to sort them in ascending order to get the correct ones
					allFilesAfterBlock.Sort(new BlockClipOrSkipFileComparer(true));
					var theFilesWeWant = allFilesAfterBlock.Take(blockCount);
					// Now get them in the correct order to avoid clobbering the next one.
					filesToShift = offset > 0 ? theFilesWeWant.Reverse().ToArray() :
						theFilesWeWant.ToArray();
				}
				result = new ClipShiftingResult(filesToShift.Length);
				foreach (var file in filesToShift)
				{
					result.LastAttemptedMove = file;
					file.ShiftPosition(offset);
					result.SuccessfulMoves++;
				}

				result.LastAttemptedMove = null;

				getRecordingInfo().AdjustLineNumbers(iStartBlock, offset, blockCount, preserveModifiedTime);
			}
			catch (Exception e)
			{
				if (result == null)
					result = new ClipShiftingResult(-1);
				result.Error = e;
			}
			return result;
		}

		public class ClipShiftingResult
		{
			public int Attempted { get; }
			public int SuccessfulMoves { get; internal set; }
			public IClipFile LastAttemptedMove { get; internal set; }
			public Exception Error;

			internal ClipShiftingResult(int plannedMoves)
			{
				Attempted = plannedMoves;
			}
		}
		#endregion

		#region Publishing methods

		public static void PublishAllBooks(PublishingModel publishingModel, string projectName,
			string publishRoot, IProgress progress, AudioProcessingErrorTracker errorTracker = null)
		{
			if (!RobustIO.DeleteDirectoryAndContents(publishRoot))
			{
				progress.WriteError(Format(LocalizationManager.GetString("ClipRepository.DeleteFolder",
					"Existing folder could not be deleted: {0}"), publishRoot));
				return;
			}

			var bookNames = new List<string>(GetDirectories(GetApplicationDataFolder(projectName)).Select(GetFileName));
			bookNames.Sort(publishingModel.PublishingInfo.BookNameComparer);

			foreach (var bookName in bookNames)
			{
				if (progress.CancelRequested)
					return;
				PublishAllChapters(publishingModel, projectName, bookName, publishRoot, progress,
					errorTracker);
				if (progress.ErrorEncountered)
					return;
			}
		}

		public static void PublishAllChapters(PublishingModel publishingModel, string projectName,
			string bookName, string publishRoot, IProgress progress,
			AudioProcessingErrorTracker errorTracker = null)
		{
			if (!publishingModel.IncludeBook(bookName)) // Maybe book has been deleted in Paratext.
				return;

			var bookFolder = GetBookFolder(projectName, bookName);
			var chapters = new List<int>(GetNumericDirectories(bookFolder).Select(dir => Parse(GetFileName(dir))));
			chapters.Sort();

			// Fixed, well-known name (not unique per run): if a previous run crashed before it
			// could clean up, clearing here sweeps up its leftovers before we use the folder
			// again. This runs once per book, not once per job, matching how
			// audio_processing already clears on every PrepareChapterAudio/
			// FinalizeChapterAudio call.
			var preparedChaptersFolder = PreparedChaptersFolder(projectName);
			CreateDirectory(preparedChaptersFolder);

			void CleanUpPreparedChaptersFolder()
			{
				foreach (var file in GetFiles(preparedChaptersFolder))
					RobustFile.Delete(file);
			}

			CleanUpPreparedChaptersFolder();

			var preparedChapters = new List<PreparedChapter>();

			// Pass 1: Prepare each chapter's audio (merge clips, normalize volume, reduce noise).
			foreach (var chapterNumber in chapters)
			{
				if (progress.CancelRequested)
				{
					// Intentionally checked only between chapters, not inside PrepareChapter, so a
					// chapter whose publishing has started always finishes (unless there is an
					// error) before cancellation takes effect. A deliberate cancellation gets
					// cleaned since there is presumably no need to examine the temp files in
					// order to do a forensics diagnosis of an error.
					CleanUpPreparedChaptersFolder();
					return;
				}

				PreparedChapter preparedChapter;
				try
				{
					preparedChapter = PrepareChapter(publishingModel, projectName, bookName, chapterNumber,
						preparedChaptersFolder, progress, errorTracker);
				}
				catch (Exception error)
				{
					// Something more fundamental than the anticipated, already-guarded failure
					// modes (volume normalization, noise reduction) went wrong. Leave
					// preparedChaptersFolder in place (rather than cleaning it up) so it can be
					// inspected; the next publish attempt will clear it before reuse. Abort this
					// book entirely; a book missing chapters it was expected to include isn't
					// useful, so we do not attempt to publish a partial set of its chapters.
					progress.WriteError(Format(LocalizationManager.GetString(
						"ClipRepository.ChapterPreparationFailed",
						"Unable to prepare chapter {0} of {1} for publishing: {2} Files for " +
						"investigation were left in: {3}",
						"Param 0: Chapter number; " +
						"Param 1: Book name; " +
						"Param 2: Exception message; " +
						"Param 3: Temp folder path"),
						chapterNumber, bookName, error.Message, preparedChaptersFolder));
					return;
				}

				if (preparedChapter != null)
					preparedChapters.Add(preparedChapter);
			}

			// Pass 2: Constrain the silence at each chapter-to-chapter boundary, using the same
			// combined-and-proportional algorithm used for clip/paragraph/section boundaries.
			// The outermost edges of the book (no neighboring chapter to combine with) are
			// constrained independently instead.
			if (publishingModel.ChapterPause?.Apply == true && preparedChapters.Count > 0)
			{
				try
				{
					progress.WriteMessage("   " + LocalizationManager.GetString("ConstrainChapterPause.Progress",
						"Constraining Pauses between Chapters in Audio File", "Appears in progress indicator"));

					for (int i = 1; i < preparedChapters.Count; i++)
					{
						var (previousAdjustment, currentAdjustment) = ConstrainBoundary(preparedChapters[i - 1].WavPath,
							preparedChapters[i].WavPath, publishingModel.ChapterPause, progress);
						// Each adjustment is recorded against the chapter whose own edge actually
						// moved, so the exported verse-index timing for both chapters reflects
						// the chapter audio as it now exists.
						preparedChapters[i - 1].TrailingOffsetSeconds = previousAdjustment;
						preparedChapters[i].LeadingOffsetSeconds = currentAdjustment;
					}

					preparedChapters[0].LeadingOffsetSeconds = ConstrainOuterEdge(preparedChapters[0].WavPath, true,
						publishingModel.ChapterPause.Min, publishingModel.ChapterPause.Max, progress);
					preparedChapters[preparedChapters.Count - 1].TrailingOffsetSeconds = ConstrainOuterEdge(
						preparedChapters[preparedChapters.Count - 1].WavPath, false,
						publishingModel.ChapterPause.Min, publishingModel.ChapterPause.Max, progress);
				}
				catch (Exception e)
				{
					var msg = LocalizationManager.GetString("ClipRepository.ConstrainChapterPauseError",
						"Error trying to constrain pauses between chapters");
					Logger.WriteError(msg, e);
					// Unlike the per-chapter Tier-1 operations, this pass runs once for the
					// whole book, so there is nothing to "stop retrying" -- whatever pairs were
					// already constrained stay constrained, and the rest proceed to Pass 3
					// unconstrained for chapter pause, same as any other optional enhancement
					// that fails.
					progress?.WriteWarning($"{msg}:\n {e.Message}");
				}
			}

			// Pass 3: Finalize (verse-index files, standard-normalize, encode to final output).
			foreach (var preparedChapter in preparedChapters)
			{
				if (progress.CancelRequested)
				{
					CleanUpPreparedChaptersFolder();
					return;
				}

				try
				{
					PublishVerseIndexFiles(publishRoot, bookName, preparedChapter.ChapterNumber, preparedChapter.ClipFiles,
						publishingModel, progress, preparedChapter.LeadingOffsetSeconds, preparedChapter.ClipDurationAdjustments,
						preparedChapter.TrailingOffsetSeconds);
					publishingModel.PublishingMethod.FinalizeChapterAudio(publishRoot, bookName,
						preparedChapter.ChapterNumber, preparedChapter.WavPath, progress, publishingModel);
				}
				catch (Exception error)
				{
					// Same policy as Pass 1: leave preparedChaptersFolder in place for inspection
					// and abort the whole book rather than publishing a partial set of chapters.
					var msg = Format(LocalizationManager.GetString(
						"ClipRepository.ChapterFinalizationFailed",
						"Unable to finalize chapter {0} of {1} for publishing: {2}",
						"Param 0: Chapter number; Param 1: Book name; Param 2: Exception message"),
						preparedChapter.ChapterNumber, bookName, error.Message);
					Logger.WriteError(msg, error);
					progress.WriteError(msg);
					return;
				}

				if (progress.ErrorEncountered)
					return;
			}

			CleanUpPreparedChaptersFolder();
		}

		private static string[] GetSoundFilesInFolder(string path) =>
			GetFiles(path, "*.wav");

		public static bool GetDoAnyClipsExistForProject(string projectName)
		{
			return GetFiles(GetApplicationDataFolder(projectName), "*.wav", SearchOption.AllDirectories).Any();
		}

		public static bool GetDoAnyClipsExistInChapter(string projectName, string bookName, int chapter)
		{
			return GetSoundFilesInFolder(GetChapterFolder(projectName, bookName, chapter)).Any();
		}

		/// <summary>
		/// A chapter's merged, volume-normalized/noise-reduced audio, staged for
		/// chapter-boundary pause constraining (Pass 2) and finalization (Pass 3).
		/// </summary>
		private class PreparedChapter
		{
			public int ChapterNumber { get; }
			public string[] ClipFiles { get; }
			public string WavPath { get; }

			/// <summary>
			/// The net adjustment (seconds) ConstrainBoundary applied to each clip's effective
			/// duration during MergeAudioFiles, in the same order as ClipFiles. Used to correct
			/// verse-index timing (see GetVerseIndexFileContents).
			/// </summary>
			public IReadOnlyList<double> ClipDurationAdjustments { get; }

			/// <summary>
			/// The net adjustment (seconds) applied to this chapter's own leading edge during
			/// Pass 2 (ConstrainOuterEdge for a book's first chapter, or ConstrainBoundary's
			/// currentAdjustment for an interior chapter boundary). Zero when chapter pause is
			/// off. Set after construction, once Pass 2 has run. Used to correct verse-index
			/// timing (see GetVerseIndexFileContents).
			/// </summary>
			public double LeadingOffsetSeconds { get; set; }

			/// <summary>
			/// The net adjustment (seconds) applied to this chapter's own trailing edge during
			/// Pass 2 (ConstrainOuterEdge for a book's last chapter, or ConstrainBoundary's
			/// previousAdjustment for an interior chapter boundary). Zero when chapter pause is
			/// off. Set after construction, once Pass 2 has run. Unlike LeadingOffsetSeconds,
			/// this only ever affects the chapter's last verse-index entry, since nothing in the
			/// chapter comes after it. Used to correct verse-index timing (see
			/// GetVerseIndexFileContents).
			/// </summary>
			public double TrailingOffsetSeconds { get; set; }

			public PreparedChapter(int chapterNumber, string[] clipFiles, string wavPath,
				IReadOnlyList<double> clipDurationAdjustments)
			{
				ChapterNumber = chapterNumber;
				ClipFiles = clipFiles;
				WavPath = wavPath;
				ClipDurationAdjustments = clipDurationAdjustments;
			}
		}

		/// <summary>
		/// Merges the chapter's clips and runs Pass 1 audio preparation (volume normalization,
		/// noise reduction). Returns null if the chapter has no (valid) clips -- not an error,
		/// just nothing to publish for this chapter.
		/// </summary>
		private static PreparedChapter PrepareChapter(PublishingModel publishingModel, string projectName,
			string bookName, int chapterNumber, string preparedChaptersFolder, IProgress progress,
			AudioProcessingErrorTracker errorTracker)
		{
			var clipFiles = GetSoundFilesInFolder(GetChapterFolder(projectName, bookName, chapterNumber));
			if (clipFiles.Length == 0)
				return null;

			// If a clip file is invalid, it will cause the export to abort. Although rare, it
			// is annoying and confusing to users. Better to just delete the bogus file and let
			// the user know.
			if (RemoveInvalidWavFiles(progress, ref clipFiles) && clipFiles.Length == 0)
				return null;

			clipFiles = clipFiles.OrderBy(name =>
			{
				if (TryParse(GetFileNameWithoutExtension(name), out var result))
					return result;
				throw new Exception(Format(LocalizationManager.GetString("ClipRepository.UnexpectedWavFile", "Unexpected WAV file: {0}"), name));
			}).ToArray();

			publishingModel.FilesInput += clipFiles.Length;
			publishingModel.FilesOutput++;

			progress.WriteMessage("{0} {1}", bookName, chapterNumber.ToString());

			// Clip file names are the 0-based block numbers, and there can be gaps in
			// the sequence (unrecorded or invalid clips), so a clip's position in the
			// merge does not necessarily match its block number.
			ScriptLine GetScriptLineForClip(int i)
			{
				var lineNumber = Parse(GetFileNameWithoutExtension(clipFiles[i]));
				try
				{
					return publishingModel.PublishingInfo.GetUnfilteredBlock(bookName, chapterNumber, lineNumber);
				}
				catch (ArgumentOutOfRangeException)
				{
					// Extraneous clip (reported after merging); it has no script block.
					return null;
				}
			}

			var pathToJoinedWavFile = Combine(preparedChaptersFolder, "chapter_" + chapterNumber + ".wav");
			var clipDurationAdjustments = MergeAudioFiles(clipFiles, pathToJoinedWavFile, progress, publishingModel, GetScriptLineForClip, projectName, errorTracker);

			var lastClipFile = clipFiles.LastOrDefault();
			if (lastClipFile != null)
			{
				int lineNumber = Parse(GetFileNameWithoutExtension(lastClipFile));
				try
				{
					publishingModel.PublishingInfo.GetUnfilteredBlock(bookName, chapterNumber, lineNumber);
				}
				catch (ArgumentOutOfRangeException)
				{
					progress.WriteWarning(Format(LocalizationManager.GetString("ClipRepository.ExtraneousClips",
						"Unexpected clips were encountered in the folder for {0} {1}.",
						"Param 0: Book name; Param 1: Chapter number"), bookName, chapterNumber));
				}
			}

			var preparedWavPath = publishingModel.PublishingMethod.PrepareChapterAudio(
				pathToJoinedWavFile, progress, publishingModel);
			return new PreparedChapter(chapterNumber, clipFiles, preparedWavPath, clipDurationAdjustments);
		}

		private static bool RemoveInvalidWavFiles(IProgress progress, ref string[] clipFiles)
		{
			// Although it is rare, we occasionally encounter a clip file that is corrupt
			// (usually empty). We don't know what causes this. It could be something in
			// HearThis, but I'm guessing that it is some kind of hardware glitch or system
			// software failure. This causes the export to fail, and sadly the
			// only recourse is to re-record it (or restore it from a backup if a valid
			// backup exists).
			var removedAny = false;
			for (var i = 0; i < clipFiles.Length; i++)
			{
				if (IsInvalidClipFile(clipFiles[i], progress))
				{
					clipFiles[i] = null;
					removedAny = true;
				}
			}

			if (removedAny)
				clipFiles = clipFiles.Where(f => f != null).ToArray();

			return removedAny;
		}

		/// <param name="files">Clip WAV files, in the order they should be joined</param>
		/// <param name="pathToJoinedWavFile">Destination path for the merged WAV</param>
		/// <param name="progress">Progress/error reporter</param>
		/// <param name="audioNormalization">Pause/volume/noise settings; pass null to skip all
		/// post-processing and just join the clips</param>
		/// <param name="getScriptLine">Given a clip's index in <paramref name="files"/>, returns
		/// its ScriptLine (or null if none), used to pick the applicable pause type at each
		/// boundary</param>
		/// <param name="projectName">Project whose scratch folders to use, so concurrent
		/// publishes of different projects don't collide; null uses the shared, project-less
		/// scratch folders</param>
		/// <returns>The net adjustment (seconds, positive = added, negative = removed) applied
		/// to each clip's effective duration by the clip-pause boundary loop, in the same order
		/// as <paramref name="files"/>. All zero if pause normalization didn't run.</returns>
		internal static IReadOnlyList<double> MergeAudioFiles(IReadOnlyCollection<string> files,
			string pathToJoinedWavFile, IProgress progress,
			IAudioNormalizationSettings audioNormalization = null, Func<int, ScriptLine> getScriptLine = null,
			string projectName = null, AudioProcessingErrorTracker errorTracker = null)
		{
			var clipDurationAdjustments = new double[files.Count];
			var outputDirectoryName = GetDirectoryName(pathToJoinedWavFile);
			if (files.Count == 1)
			{
				RobustFile.Copy(files.First(), pathToJoinedWavFile, true);
				return clipDurationAdjustments;
			}
			else
			{
				IReadOnlyCollection<string> pathsOfFilesToJoin;

				// audio_processing/working_copies/measure_silence are pure, disposable scratch
				// space -- nothing outside this method ever needs their contents, whether this
				// call ends up succeeding or throwing partway through (e.g. from the Fix
				// Channel and Sample Rate loop below, or from the join itself). Clean them up
				// in a finally so a failed chapter doesn't leave stray files in these
				// machine-wide, project-shared folders until some later call happens to reuse
				// (and start-of-use-clear) the same ones.
				try
				{
					#region Audio Post-Processing Functionality

					// The pause settings are accessed with null-conditional operators because
					// they can be null if they were never initialized. Each disjunct checks
					// errorTracker separately so a step that has failed persistently stops being
					// re-attempted (and re-warned about) for later chapters.
					if (audioNormalization != null &&
					    (((errorTracker?.ShouldAttempt(AudioProcessingStep.PauseNormalization) ?? true) &&
					      (audioNormalization.ClipPause?.Apply == true ||
					       audioNormalization.ParagraphPause?.Apply == true ||
					       audioNormalization.SectionPause?.Apply == true ||
					       audioNormalization.PostHeadingPause?.Apply == true)) ||
					     (audioNormalization.ReduceNoise &&
					      (errorTracker?.ShouldAttempt(AudioProcessingStep.NoiseReduction) ?? true))))
					{
						// Deferred until the try block below has either succeeded (in which case
						// this is always non-null -- either CopyAllFiles's result, or, under
						// double-pass noise reduction, the already-fully-noise-reduced
						// measureFiles) or failed partway through (see catch): copying every clip
						// into working_copies before we even know whether double-pass noise
						// reduction is going to replace pathsOfFilesToJoin with measureFiles anyway
						// would be a full, unread duplicate of the chapter's audio data in that case.
						pathsOfFilesToJoin = null;

						// create other temp folder and ensure it is empty
						var tempFolderPath = AudioProcessingFolder(projectName);
						CreateDirectory(tempFolderPath);
						foreach (var file in GetFiles(tempFolderPath))
							RobustFile.Delete(file);

						bool noiseReductionCompleted = false;
						string clipPathBeingNoiseReduced = null;

						#region Normalize pauses between clips
						try
						{
							progress.WriteMessage("   " + LocalizationManager.GetString(
								"ClipRepository.NormalizingAudio.Progress",
								"Normalizing clip audio...",
								"Appears in progress indicator"));

							var measurePerClipNoise = false;
							if (audioNormalization.ReduceNoise &&
								(errorTracker?.ShouldAttempt(AudioProcessingStep.NoiseReduction) ?? true))
							{
								// Measuring silence in noise-reduced copies lets the boundary-
								// constraining loop below see past background noise. In double-pass
								// mode, those same copies also become the audio that gets joined, so
								// clips get noise-reduced twice -- once individually here, once again
								// for the whole chapter in PublishingMethodBase.PrepareChapterAudio;
								// in single-pass mode, only that second, whole-chapter pass affects
								// published audio, and these copies serve measurement alone.
								//
								// That measurement is only worth running when something will read it:
								// always true in double-pass (it feeds the join), and in single-pass
								// only when some pause type is enabled (so the loop below actually
								// measures a boundary). With single-pass and every pause type
								// unchecked, neither holds, so skip it -- a real per-clip noise-
								// reduction pass whose result nothing would read.
								measurePerClipNoise = NoiseReductionModeIsDoublePass ||
									audioNormalization.ClipPause?.Apply == true ||
									audioNormalization.ParagraphPause?.Apply == true ||
									audioNormalization.SectionPause?.Apply == true ||
									audioNormalization.PostHeadingPause?.Apply == true;
							}
							IReadOnlyCollection<string> pathsOfFilesToMeasure;
							if (measurePerClipNoise)
							{
								var measureFolderPath = MeasureSilenceFolder(projectName);
								CreateDirectory(measureFolderPath);
								foreach (var file in GetFiles(measureFolderPath))
									RobustFile.Delete(file);

								var measureFiles = new string[files.Count];
								for (int i = 0; i < files.Count; i++)
								{
									var clipPath = files.ElementAt(i);
									clipPathBeingNoiseReduced = clipPath;
									measureFiles[i] = Combine(measureFolderPath, GetFileName(clipPath));
									ReduceNoise(clipPath, measureFiles[i], progress);

									if (NoiseReductionModeIsDoublePass)
									{
										// arnndn pads its output up to the next 10ms frame boundary,
										// so in double-pass mode (where this noise-reduced copy becomes
										// the audio that gets joined and published) that padding has to
										// be folded in here to keep verse-label timestamps in sync with
										// the actual joined audio.
										clipDurationAdjustments[i] +=
											GetWavDurationInSeconds(measureFiles[i]) -
											GetWavDurationInSeconds(clipPath);
									}
								}
								pathsOfFilesToMeasure = measureFiles;

								// Every clip's reduction above succeeded -- an earlier failure
								// would already have thrown us into the catch block below,
								// leaving pathsOfFilesToJoin null -- so it's safe to treat these
								// noise-reduced copies as the files we edit in place and join.
								pathsOfFilesToJoin = NoiseReductionModeIsDoublePass ? measureFiles :
									CopyAllFiles(files, projectName);
								errorTracker?.RecordSuccess(AudioProcessingStep.NoiseReduction);
							}
							else
							{
								pathsOfFilesToJoin = CopyAllFiles(files, projectName);
								pathsOfFilesToMeasure = pathsOfFilesToJoin;
							}

							noiseReductionCompleted = true;

							if (errorTracker?.ShouldAttempt(AudioProcessingStep.PauseNormalization) ?? true)
							{
								// For each clip, except the first...
								for (int i = 1; i < pathsOfFilesToJoin.Count; i++)
								{
									var pause = GetPauseToApply(audioNormalization, getScriptLine, i);

									if (pause != null)
									{
										var previousFilePath = pathsOfFilesToJoin.ElementAt(i - 1);
										var currentFilePath = pathsOfFilesToJoin.ElementAt(i);

										var (previousAdjustment, currentAdjustment) =
											ConstrainBoundary(previousFilePath, currentFilePath,
											pause, progress,
											pathsOfFilesToMeasure.ElementAt(i - 1),
											pathsOfFilesToMeasure.ElementAt(i));
										clipDurationAdjustments[i - 1] += previousAdjustment;
										clipDurationAdjustments[i] += currentAdjustment;
									}
								}
								errorTracker?.RecordSuccess(AudioProcessingStep.PauseNormalization);
							}
						}
						catch (Exception e)
						{
							var msg = noiseReductionCompleted
								? LocalizationManager.GetString("ClipRepository.PauseNormalizationError",
									"Error trying to normalize pauses in combined audio file")
								: LocalizationManager.GetString("ClipRepository.NoiseReductionError",
									"Error trying to reduce noise in clips to be joined");
							var msgException = $"{msg}:\n {e.Message}";
							Logger.WriteError(msg, e);
							if (noiseReductionCompleted)
								errorTracker?.RecordFailure(AudioProcessingStep.PauseNormalization);
							// Only count this against the noise-reduction tracker if the per-clip
							// noise-reduction loop itself is what failed (not, e.g., CopyAllFiles
							// failing in the non-ReduceNoise branch).
							else if (audioNormalization.ReduceNoise)
								errorTracker?.RecordFailure(AudioProcessingStep.NoiseReduction,
									clipPathBeingNoiseReduced);
							progress?.WriteWarning(msgException);

							// If the failure happened before pathsOfFilesToJoin got assigned
							// above (e.g. partway through the per-clip noise-reduction loop), it
							// must not be left null, or (worse) pointing at the original,
							// unprotected clip files -- the "Fix Channel and Sample Rate" region
							// below edits every path in pathsOfFilesToJoin in place.
							if (pathsOfFilesToJoin == null)
								pathsOfFilesToJoin = CopyAllFiles(files, projectName);
						}
						#endregion

						#region Fix Channel and Sample Rate

						// for each section (verse)
						for (int i = 0; i < pathsOfFilesToJoin.Count; i++)
						{
							var cFilePath = pathsOfFilesToJoin.ElementAt(i);
							var cFileName = GetFileName(cFilePath);

							var tmpPath = Combine(tempFolderPath, cFileName);
							File.Move(cFilePath, tmpPath);
							File.Delete(cFilePath);

							// fix channel and sample rate so shntool can merge them
							const int channel = 1;
							const int sampleRate = 44100;
							FixChannelSampleRate(tmpPath, cFilePath, channel, sampleRate, progress);

							// delete temp file
							File.Delete(tmpPath);
						}

						#endregion
					}
					else
						pathsOfFilesToJoin = files.ToArray();
					#endregion

					var fileList = GetTempFileName();
					File.WriteAllLines(fileList, pathsOfFilesToJoin);
					progress.WriteMessage("   " + LocalizationManager.GetString("ClipRepository.MergeAudioProgress", "Joining clips", "Appears in progress indicator"));
					var arguments = Format("join -d \"{0}\" -F \"{1}\" -O always -r none", outputDirectoryName,
						fileList);
					RunCommandLine(progress, FileLocationUtilities.GetFileDistributedWithApplication(false, "shntool.exe"), arguments);

					// Passing just the directory name for output file means the output file is ALWAYS joined.wav.
					// It's possible to pass more of a file name, but that just makes things more complex, because
					// shntool will always prepend 'joined' to the name we really want.
					// Some callers actually want the name to be 'joined.wav'. If not, we just rename it afterward.
					var outputFilePath = pathToJoinedWavFile;
					if (GetFileName(pathToJoinedWavFile) != "joined.wav")
					{
						outputFilePath = Combine(outputDirectoryName, "joined.wav");
					}
					if (!File.Exists(outputFilePath))
					{
						throw new ApplicationException(
							"shntool.exe failed to produce the file of the joined clips.");
					}
					if (GetFileName(pathToJoinedWavFile) != "joined.wav")
					{
						RobustFile.Delete(pathToJoinedWavFile);
						RobustFile.Move(outputFilePath, pathToJoinedWavFile);
					}
				}
				finally
				{
					ClearFolderIfExists(AudioProcessingFolder(projectName));
					ClearFolderIfExists(WorkingCopiesFolder(projectName));
					ClearFolderIfExists(MeasureSilenceFolder(projectName));
				}
			}

			return clipDurationAdjustments;
		}

		/// <summary>
		/// Deletes every file directly inside <paramref name="folderPath"/>, if it exists.
		/// Used to clean up scratch/working folders once their contents are no longer needed,
		/// rather than leaving them for the next run's start-of-use clearing to sweep up.
		/// </summary>
		private static void ClearFolderIfExists(string folderPath)
		{
			// Ignores the success/failure result: this is low-stakes scratch space, not worth
			// failing (or even warning about) an otherwise-successful export over. If something
			// has a file in there locked, cleanup just doesn't happen this time -- same
			// fallback as before this method existed, when nothing ever cleaned these up until
			// the next run's start-of-use clearing.
			RobustIO.DeleteDirectoryAndContents(folderPath);
		}

		/// <summary>
		/// Selects the pause settings to apply between clip <paramref name="i"/> and the
		/// preceding clip. The most specific applicable pause type wins: a section pause
		/// (when the clip is the first heading of a section) beats a paragraph pause (when
		/// the clip starts a paragraph), which beats the default clip pause.
		/// </summary>
		/// <remarks>
		/// ENHANCE: only looks at whether clip <paramref name="i"/> itself starts a
		/// paragraph/section -- if the true preceding block was never recorded (e.g. a user
		/// records two sentences spanning a paragraph break as a single clip), this can pick
		/// the wrong pause type for the boundary. Should be extremely rare in practice.
		/// </remarks>
		internal static PauseData GetPauseToApply(IAudioNormalizationSettings audioNormalization,
			Func<int, ScriptLine> getScriptLine, int i)
		{
			PauseData pause = null;

			if (audioNormalization.ClipPause?.Apply == true)
				pause = audioNormalization.ClipPause;
			if (getScriptLine != null)
			{
				var scriptLine = getScriptLine(i);
				if (scriptLine != null)
				{
					if (audioNormalization.ParagraphPause?.Apply == true &&
					    scriptLine.ParagraphStart)
					{
						pause = audioNormalization.ParagraphPause;
					}
					if (audioNormalization.SectionPause?.Apply == true &&
					    scriptLine.Heading && getScriptLine(i - 1)?.Heading != true)
					{
						pause = audioNormalization.SectionPause;
					}
					if (audioNormalization.PostHeadingPause?.Apply == true &&
					    getScriptLine(i - 1)?.Heading == true &&
					    scriptLine.Heading != true)
					{
						pause = audioNormalization.PostHeadingPause;
					}
				}
			}

			return pause;
		}

		/// <summary>
		/// Lets <paramref name="adjustment"/> replace the content of <paramref name="filePath"/>,
		/// guaranteeing that if it throws, <paramref name="filePath"/> is left exactly as it was
		/// rather than missing or half-written. Returns whatever <paramref name="adjustment"/>
		/// returns.
		/// </summary>
		private static double AdjustAudioFileWithRollback(string filePath,
			Func<string, string, double> adjustment)
		{
			// The backup is never processed as audio, so its extension doesn't matter. The
			// adjustment delegate, however, can be expected to make inferences about the type
			// based on the file extension, so it needs to match filePath's.
			var tempPath = ChangeExtension(Combine(GetTempPath(), GetRandomFileName()),
				GetExtension(filePath));
			var backupPath = GetTempFileName();
			RobustFile.Copy(filePath, backupPath, true);
			try
			{
				RobustFile.Move(filePath, tempPath, true);
				var result = adjustment(tempPath, filePath);
				RobustFile.Delete(tempPath);
				RobustFile.Delete(backupPath);
				return result;
			}
			catch
			{
				RobustFile.Copy(backupPath, filePath, true);
				RobustFile.Delete(backupPath);
				throw;
			}
		}

		/// <summary>
		/// Constrains the silence at the boundary between <paramref name="previousFilePath"/>
		/// and <paramref name="currentFilePath"/> to fall within <paramref name="pause"/>'s
		/// [Min, Max] range. Measures the trailing silence of the previous file and the leading
		/// silence of the current file (or, if <paramref name="previousMeasurePath"/>/
		/// <paramref name="currentMeasurePath"/> are supplied, measures those instead -- used by
		/// the clip-level caller to measure noise-reduced copies so background noise cannot
		/// obscure where the real silence is), treats their sum as the boundary's total pause
		/// duration, and if that total falls outside the range, either adds the shortfall to the
		/// start of the current file, or proportionally trims the excess from the end of the
		/// previous file and the start of the current file, weighted by how much natural
		/// silence each side already has.
		/// </summary>
		/// <returns>The net amount of silence added (positive) or removed (negative) on each
		/// side.</returns>
		internal static (double previousAdjustment, double currentAdjustment) ConstrainBoundary(
			string previousFilePath, string currentFilePath, PauseData pause,
			IProgress progress, string previousMeasurePath = null, string currentMeasurePath = null)
		{
			var trailingSilencePrevious = GetDurationOfTrailingSilence(
				previousMeasurePath ?? previousFilePath, progress);
			var leadingSilenceCurrent = GetDurationOfLeadingSilence(
				currentMeasurePath ?? currentFilePath, progress);
			var totalExistingPause = trailingSilencePrevious + leadingSilenceCurrent;

			if (totalExistingPause < pause.Min)
			{
				var diff = pause.Min - totalExistingPause;

				// Add pause to beginning of clip
				AdjustAudioFileWithRollback(currentFilePath, (tempPath, destPath) =>
				{
					AddSilence(tempPath, destPath, diff, 0);
					return diff;
				});

				return (0, diff);
			}

			if (totalExistingPause > pause.Max)
			{
				var takeOffAll = totalExistingPause - pause.Max;
				var ratioPreviousToCurrent = Math.Abs(trailingSilencePrevious) /
				                             (Math.Abs(trailingSilencePrevious) +
				                              Math.Abs(leadingSilenceCurrent));
				var ratioCurrentToPrevious = 1 - ratioPreviousToCurrent;
				var takeOffEndPrevious = takeOffAll * ratioPreviousToCurrent;
				var takeOffBeginCurrent = takeOffAll * ratioCurrentToPrevious;

				// Remove excess pause from end of previous clip. RemoveTrailingSilence operates on
				// whole samples, so we measure the real duration change instead of trusting the
				// request, so callers can rely on this return value.
				var actualPreviousAdjustment = AdjustAudioFileWithRollback(previousFilePath,
					(tempPath, destPath) =>
					{
						var originalDuration = GetWavDurationInSeconds(tempPath);
						RemoveTrailingSilence(tempPath, destPath, takeOffEndPrevious);
						return GetWavDurationInSeconds(destPath) - originalDuration;
					});

				// Remove excess pause from start of current clip; same actual-vs-requested
				// consideration as above.
				var actualCurrentAdjustment = AdjustAudioFileWithRollback(currentFilePath,
					(tempPath, destPath) =>
					{
						var originalDuration = GetWavDurationInSeconds(tempPath);
						RemoveLeadingSilence(tempPath, destPath, takeOffBeginCurrent);
						return GetWavDurationInSeconds(destPath) - originalDuration;
					});

				return (actualPreviousAdjustment, actualCurrentAdjustment);
			}

			return (0, 0);
		}

		private static double GetWavDurationInSeconds(string wavPath)
		{
			// This calculation is more precise than WaveFileReader.TotalTime, which loses sub-
			// millisecond precision. (Trim/pad amounts can differ from the request by a small
			// fraction of a sample). Note that AverageBytesPerSecond is exact for uncompressed
			// PCM, which is all HearThis ever produces or reads.
			using (var reader = new WaveFileReader(wavPath))
				return (double)reader.Length / reader.WaveFormat.AverageBytesPerSecond;
		}

		/// <summary>
		/// Constrains the leading (<paramref name="isLeading"/> true) or trailing (false)
		/// silence of <paramref name="wavPath"/> to fall within [<paramref name="min"/>,
		/// <paramref name="max"/>]. Used for the outermost edges of a book (the first
		/// chapter's leading edge, the last chapter's trailing edge), which have no
		/// neighboring chapter to combine with -- unlike interior boundaries, which use
		/// ConstrainBoundary.
		/// </summary>
		/// <returns>The net amount of silence added (positive) or removed (negative).</returns>
		internal static double ConstrainOuterEdge(string wavPath, bool isLeading, double min, double max,
			IProgress progress)
		{
			var existingPause = isLeading
				? GetDurationOfLeadingSilence(wavPath, progress)
				: GetDurationOfTrailingSilence(wavPath, progress);

			if (existingPause < min)
			{
				var diff = min - existingPause;
				AdjustAudioFileWithRollback(wavPath, (tempPath, destPath) =>
				{
					if (isLeading)
						AddSilence(tempPath, destPath, diff, 0);
					else
						AddSilence(tempPath, destPath, 0, diff);
					return diff;
				});
				return diff;
			}

			if (existingPause > max)
			{
				var diff = existingPause - max;
				// RemoveLeadingSilence and RemoveTrailingSilence operate on whole samples,
				// so we measure the real duration change instead of trusting the
				// request, so callers can rely on this return value.
				return AdjustAudioFileWithRollback(wavPath, (tempPath, destPath) =>
				{
					var originalDuration = GetWavDurationInSeconds(tempPath);
					if (isLeading)
						RemoveLeadingSilence(tempPath, destPath, diff);
					else
						RemoveTrailingSilence(tempPath, destPath, diff);
					return GetWavDurationInSeconds(destPath) - originalDuration;
				});
			}

			return 0;
		}

		private static IReadOnlyCollection<string> CopyAllFiles(IReadOnlyCollection<string> srcPaths, string projectName)
		{
			var retArray = new string[srcPaths.Count];

			// create other temp folder and ensure it is empty
			var tempFolderPath = WorkingCopiesFolder(projectName);
			CreateDirectory(tempFolderPath);
			foreach (var file in GetFiles(tempFolderPath))
				RobustFile.Delete(file);

			for (int i = 0; i < srcPaths.Count; i++)
			{
				var currentFilePath = srcPaths.ElementAt(i);
				var newPath = Combine(tempFolderPath, GetFileName(currentFilePath));
				RobustFile.Copy(currentFilePath, newPath, true);
				retArray[i] = newPath;
			}

			return retArray;
		}

		public static void ReduceNoise(string sourcePath, string destPath, IProgress progress)
		{
			// reduce noise command that does not use neural network
			// var arguments = $"-i {sourcePath} -af lowpass=5000,highpass=200,afftdn=nf=-25 {destPath}";

			// Get neural network file to reduce background noise
			var neuralFilterPath = FileLocationUtilities.GetFileDistributedWithApplication(@"cb.rnnn");
			Debug.Assert(File.Exists(neuralFilterPath));
			// The model path is a filter option value, so it needs ffmpeg's own filter
			// escaping (single quotes, forward slashes, and an escaped colon) rather than
			// shell-style double quotes. The whole -af value is then wrapped in shell-style
			// double quotes below, since the model path (under Program Files) contains a
			// space, which would otherwise split it into two arguments.
			var neuralFilterPathFFmpeg = $"'{neuralFilterPath.Replace("\\", "/").Replace(":", @"\:")}'";

			// arnndn is applied directly to the audio stream, preserving the channel
			// count. HearThis clips are mono; stereo-only filters (channelsplit,
			// dialoguenhance) must not be used here because feeding them mono audio
			// makes ffmpeg upmix it and the dialogue extraction then attenuates the
			// speech by several dB. (arnndn itself processes at 48 kHz, so the output
			// sample rate is 48000 regardless of the input rate.)
			var arguments = $@"-i ""{sourcePath}"" -af ""arnndn=m={neuralFilterPathFFmpeg}"" ""{destPath}""";
			RunCommandLine(progress, FFmpegExePath, arguments);
		}

		/// <summary>
		/// Writes <paramref name="sourcePath"/>'s audio to <paramref name="destPath"/> with
		/// <paramref name="time"/> seconds of PCM data removed from the start, trimmed at exact
		/// sample precision and never more than requested -- this is what lets callers trim
		/// right up to a measured silence boundary without any risk of cutting into the audio
		/// beyond it. Only reads <paramref name="sourcePath"/>, so a failure partway through
		/// writing <paramref name="destPath"/> can never corrupt or lose the source audio, but
		/// it can leave <paramref name="destPath"/> itself partially written; a caller that
		/// needs <paramref name="destPath"/> left untouched on failure, such as when writing
		/// over an existing file, must restore it itself (see
		/// <see cref="AdjustAudioFileWithRollback"/> for the pattern used elsewhere in this
		/// class).
		/// </summary>
		public static void RemoveLeadingSilence(string sourcePath, string destPath, double time)
		{
			TrimPcm(sourcePath, destPath, time, 0);
		}

		/// <summary>
		/// As <see cref="RemoveLeadingSilence"/>, but removes <paramref name="time"/>
		/// seconds of PCM data from the end instead of the start.
		/// </summary>
		public static void RemoveTrailingSilence(string sourcePath, string destPath, double time)
		{
			TrimPcm(sourcePath, destPath, 0, time);
		}

		/// <summary>
		/// Copies <paramref name="sourcePath"/>'s PCM audio to <paramref name="destPath"/>,
		/// dropping <paramref name="secondsFromStart"/> seconds from the beginning and
		/// <paramref name="secondsFromEnd"/> seconds from the end. Both amounts are converted to
		/// whole sample frames independently (so a caller that only wants to trim one edge can
		/// pass 0 for the other without it affecting the other edge's rounding), and always
		/// rounded down: a boundary that falls between two samples leaves the audio on both
		/// sides intact rather than risking removal of a sample beyond what was requested.
		/// </summary>
		private static void TrimPcm(string sourcePath, string destPath, double secondsFromStart,
			double secondsFromEnd)
		{
			using (var reader = new WaveFileReader(sourcePath))
			{
				var format = reader.WaveFormat;
				var blockAlign = format.BlockAlign;
				var totalLength = reader.Length;

				var startPosition = Math.Max(0, Math.Min(totalLength,
					(long)Math.Floor(secondsFromStart * format.SampleRate) * blockAlign));
				var endPosition = Math.Max(startPosition, Math.Min(totalLength,
					totalLength - (long)Math.Floor(secondsFromEnd * format.SampleRate) * blockAlign));

				reader.Position = startPosition;
				using (var writer = new WaveFileWriter(destPath, format))
				{
					var buffer = new byte[blockAlign * 4096];
					var remaining = endPosition - startPosition;
					while (remaining > 0)
					{
						var read = reader.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
						if (read <= 0)
							break;
						writer.Write(buffer, 0, read);
						remaining -= read;
					}
				}
			}
		}

		/// <summary>
		/// Writes <paramref name="sourcePath"/>'s audio to <paramref name="destPath"/> with
		/// <paramref name="beginPause"/>/<paramref name="endPause"/> seconds of padding added
		/// before/after it, generated in the source's own format.
		/// </summary>
		public static void AddSilence(string sourcePath, string destPath, double beginPause,
			double endPause)
		{
			using (var reader = new WaveFileReader(sourcePath))
			{
				var format = reader.WaveFormat;
				using (var writer = new WaveFileWriter(destPath, format))
				{
					WritePadding(writer, format, beginPause);
					reader.CopyTo(writer);
					WritePadding(writer, format, endPause);
				}
			}
		}

		/// <summary>
		/// Writes <paramref name="seconds"/> worth of padding to <paramref name="writer"/> in
		/// <paramref name="format"/>.
		/// </summary>
		/// <remarks>
		/// ENHANCE: The pause padding is currently plain digital silence. Consider changing to a
		/// loop of sampled room tone.
		/// </remarks>
		private static void WritePadding(WaveFileWriter writer, WaveFormat format, double seconds)
		{
			var frameCount = (long)Math.Round(seconds * format.SampleRate);
			var silence = new byte[format.BlockAlign * 4096];
			var remaining = frameCount * format.BlockAlign;
			while (remaining > 0)
			{
				var chunk = (int)Math.Min(silence.Length, remaining);
				writer.Write(silence, 0, chunk);
				remaining -= chunk;
			}
		}

		// There is intentionally no UI to let users change or override these settings, but they
		// are implemented as settings (rather than constants) so they can still be adjusted in
		// the field for testing and tuning if that becomes necessary. The sanity bounds applied
		// below only need to rule out values that would be destructive or make ffmpeg error out
		// -- they are deliberately wider than the shipped defaults, so field tuning away from
		// those defaults remains possible.
		// Normal recording practice keeps speech peaks below about -6 to -12 dBFS (headroom
		// against clipping), so a noise floor any looser than -15dB risks classifying real
		// speech, not just background noise, as silence -- exactly the kind of misclassification
		// that can get real audio deleted during trimming.
		private const double kMinSilenceDetectionNoiseFloorDb = -70;
		private const double kMaxSilenceDetectionNoiseFloorDb = -15;
		private const double kMinSilenceDetectionMinDurationSeconds = 0.01;
		private const double kMaxSilenceDetectionMinDurationSeconds = 2.0;

		internal static string SilenceDetectFilter
		{
			get
			{
				var noiseFloorDb = Clamp(Settings.Default.SilenceDetectionNoiseFloorDb,
					kMinSilenceDetectionNoiseFloorDb, kMaxSilenceDetectionNoiseFloorDb,
					DefaultSettingValue(nameof(Settings.Default.SilenceDetectionNoiseFloorDb)));
				var minDuration = Clamp(Settings.Default.SilenceDetectionMinDurationSeconds,
					kMinSilenceDetectionMinDurationSeconds, kMaxSilenceDetectionMinDurationSeconds,
					DefaultSettingValue(nameof(Settings.Default.SilenceDetectionMinDurationSeconds)));
				return $"silencedetect=noise={noiseFloorDb.ToString(CultureInfo.InvariantCulture)}dB:" +
					$"d={minDuration.ToString("0.######", CultureInfo.InvariantCulture)}";
			}
		}

		private const double kMinLeadingSilenceBlipSeconds = 0;
		private const double kMaxLeadingSilenceBlipSeconds = 0.2;

		// The `silencedetect` filter reports every silence in the stream, not just leading
		// silence, so only a silence starting within this many seconds of the beginning counts
		// as leading. This must stay well short of real speech -- even the shortest deliberate
		// spoken syllable runs tens of milliseconds longer than this -- because anything within
		// the window gets discarded along with the silence when a clip's edge is trimmed down to
		// a pause's maximum. It exists only to tolerate a brief mechanical or incidental noise
		// right at the start of a recording (e.g. a button click or key press picked up by the
		// mic), not to allow for real content.
		internal static double MaxStartOfLeadingSilence =>
			Clamp(Settings.Default.MaxLeadingSilenceBlipSeconds,
				kMinLeadingSilenceBlipSeconds, kMaxLeadingSilenceBlipSeconds,
				DefaultSettingValue(nameof(Settings.Default.MaxLeadingSilenceBlipSeconds)));

		private static double Clamp(double value, double min, double max) =>
			Math.Max(min, Math.Min(max, value));

		// NaN defeats Math.Min/Math.Max's comparisons (every comparison against NaN is false),
		// so it would otherwise pass through unclamped instead of being caught by min/max. The
		// only way one of these settings is ever NaN at runtime is a hand-edited
		// HearThis.exe.config, so substituting the shipped default is as safe as the normal
		// clamp bounds already are for any other out-of-range hand-edited value.
		private static double Clamp(double value, double min, double max, double defaultIfNaN) =>
			Clamp(double.IsNaN(value) ? defaultIfNaN : value, min, max);

		// Gets the setting's own DefaultSettingValueAttribute (in case the value in the
		// app.config has been changed to an unusable value).
		private static double DefaultSettingValue(string settingName) =>
			double.Parse((string)Settings.Default.Properties[settingName].DefaultValue,
				CultureInfo.InvariantCulture);

		public static double GetDurationOfLeadingSilence(string sourcePath, IProgress progress)
		{
			var arguments = $@"-i ""{sourcePath}"" -af {SilenceDetectFilter} -f null -";
			var result = RunCommandLine(progress, FFmpegExePath, arguments);
			// ffmpeg logs the `silencedetect` results to stderr.
			return ParseDurationOfLeadingSilence(result.StandardError + result.StandardOutput);
		}

		public static double GetDurationOfTrailingSilence(string sourcePath, IProgress progress)
		{
			// Reversing the audio turns trailing silence into leading silence. (Trailing
			// silence cannot be detected directly because `silencedetect` reports a
			// silence_duration only when the silence ends before the stream does.)
			var arguments = $@"-i ""{sourcePath}"" -af areverse,{SilenceDetectFilter} -f null -";
			var result = RunCommandLine(progress, FFmpegExePath, arguments);
			return ParseDurationOfLeadingSilence(result.StandardError + result.StandardOutput);
		}

		/// <summary>
		/// Parses ffmpeg `silencedetect` output, which reports silences with lines like
		/// <c>[silencedetect @ 000001c8] silence_start: 0</c> followed by
		/// <c>[silencedetect @ 000001c8] silence_end: 1.00002 | silence_duration: 1.00002</c>,
		/// and returns the duration of the silence at the start of the audio (0 if the
		/// audio does not begin with silence).
		/// </summary>
		internal static double ParseDurationOfLeadingSilence(string silenceDetectOutput)
		{
			var match = Regex.Match(silenceDetectOutput,
				@"silence_start:\s*(?<start>-?\d+(\.\d+)?)(?s:.*?)silence_duration:\s*(?<duration>\d+(\.\d+)?)");
			if (!match.Success)
				return 0;
			var start = double.Parse(match.Groups["start"].Value, CultureInfo.InvariantCulture);
			if (start > MaxStartOfLeadingSilence)
				return 0;
			return double.Parse(match.Groups["duration"].Value, CultureInfo.InvariantCulture);
		}

		private static void FixChannelSampleRate(string sourcePath, string destPath, int channel,
			int sampleRate, IProgress progress)
		{
			var arguments = $@"-i ""{sourcePath}"" -ac {channel} -ar {sampleRate} ""{destPath}""";
			RunCommandLine(progress, FFmpegExePath, arguments);
		}
		#endregion

		private const int kMinExternalProcessTimeoutSeconds = 10;
		private const int kMaxExternalProcessTimeoutSeconds = 3600;

		/// <summary>
		/// A field-tunable timeout used for external-process calls that don't need a timeout of
		/// their own. There is intentionally no UI to let users change this setting, but it is
		/// adjustable in the field if a slow or unreliable machine ever needs a different
		/// timeout, clamped to prevent a value that would clearly be perceived as a hang or fail
		/// immediately.
		/// </summary>
		internal static int TimeoutInSeconds =>
			(int)Clamp(Settings.Default.ExternalProcessTimeoutSeconds,
				kMinExternalProcessTimeoutSeconds, kMaxExternalProcessTimeoutSeconds);

		public static ExecutionResult RunCommandLine(IProgress progress, string exePath, string arguments,
			int? timeoutInSeconds = null)
		{
			progress.WriteVerbose(exePath + " " + arguments);
			var result = CommandLineRunner.Run(exePath, arguments, null,
				timeoutInSeconds ?? TimeoutInSeconds, progress);
			result.RaiseExceptionIfFailed("");
			return result;
		}

		/// <summary>
		/// Publish Audacity Label Files or cue sheet to text files
		/// </summary>
		/// <param name="rootPath">Publishing root folder</param>
		/// <param name="bookName">English Scripture book name (spelled out)</param>
		/// <param name="chapterNumber">1-based (0 represents the introduction)</param>
		/// <param name="verseFiles">The chapter's clip WAV files, in the order they were joined</param>
		/// <param name="publishingModel">Supplies the verse-index format and publishing info</param>
		/// <param name="progress">Progress/error reporter</param>
		/// <param name="leadingOffsetSeconds">The chapter's own leading-edge pause adjustment
		/// (seconds, positive = added, negative = removed); 0 if chapter pause is off</param>
		/// <param name="clipDurationAdjustments">The net adjustment applied to each clip's
		/// effective duration by clip/paragraph/section pause normalization, in the same order
		/// as <paramref name="verseFiles"/>; null if none was applied</param>
		/// <param name="trailingOffsetSeconds">The chapter's own trailing-edge pause adjustment
		/// (seconds, positive = added, negative = removed); 0 if chapter pause is off. Only
		/// affects the last verse-index entry.</param>
		public static void PublishVerseIndexFiles(string rootPath, string bookName,
			int chapterNumber, string[] verseFiles, PublishingModel publishingModel,
			IProgress progress, double leadingOffsetSeconds = 0,
			IReadOnlyList<double> clipDurationAdjustments = null, double trailingOffsetSeconds = 0)
		{
			// get the output path
			var outputPath = ChangeExtension(
				publishingModel.PublishingMethod.GetFilePathWithoutExtension(rootPath, bookName, chapterNumber), "txt");

			try
			{
				// clear the text file if it already exists
				RobustFile.Delete(outputPath);
			}
			catch (Exception error)
			{
				progress.WriteError(error.Message);
			}

			if (publishingModel.VerseIndexFormat != PublishingModel.VerseIndexFormatType.None)
			{
				string contents = GetVerseIndexFileContents(bookName, chapterNumber, verseFiles,
					publishingModel, outputPath, leadingOffsetSeconds, clipDurationAdjustments,
					trailingOffsetSeconds);

				if (contents == null)
					return;

				try
				{
					using (StreamWriter writer = new StreamWriter(outputPath, false))
						writer.Write(contents);
				}
				catch (Exception error)
				{
					progress.WriteError(error.Message);
				}
			}
		}

		/// <param name="bookName">English Scripture book name (spelled out)</param>
		/// <param name="chapterNumber">1-based (0 represents the introduction)</param>
		/// <param name="verseFiles">The chapter's clip WAV files, in the order they were joined</param>
		/// <param name="publishingModel">Supplies the verse-index format and publishing info</param>
		/// <param name="outputPath">Destination path, used only for the cue-sheet FILE line</param>
		/// <param name="leadingOffsetSeconds">The chapter's own leading-edge pause adjustment
		/// (seconds, positive = added, negative = removed); 0 if chapter pause is off</param>
		/// <param name="clipDurationAdjustments">The net adjustment applied to each clip's
		/// effective duration by clip/paragraph/section pause normalization, in the same order
		/// as <paramref name="verseFiles"/>; null if none was applied</param>
		/// <param name="trailingOffsetSeconds">The chapter's own trailing-edge pause adjustment
		/// (seconds, positive = added, negative = removed); 0 if chapter pause is off. Only
		/// affects the last verse-index entry.</param>
		/// <returns>The verse-index file contents, or null if there's nothing to publish for
		/// this chapter (e.g. verse-level labels for the introduction)</returns>
		internal static string GetVerseIndexFileContents(string bookName, int chapterNumber,
			string[] verseFiles, PublishingModel publishingModel, string outputPath,
			double leadingOffsetSeconds = 0, IReadOnlyList<double> clipDurationAdjustments = null,
			double trailingOffsetSeconds = 0)
		{
			switch (publishingModel.VerseIndexFormat)
			{
				case PublishingModel.VerseIndexFormatType.AudacityLabelFileVerseLevel:
					return chapterNumber == 0 ? null :
						GetAudacityLabelFileContents(verseFiles, publishingModel.PublishingInfo, bookName, chapterNumber, false,
							leadingOffsetSeconds, clipDurationAdjustments, trailingOffsetSeconds);
				case PublishingModel.VerseIndexFormatType.AudacityLabelFilePhraseLevel:
					return GetAudacityLabelFileContents(verseFiles, publishingModel.PublishingInfo, bookName, chapterNumber, true,
						leadingOffsetSeconds, clipDurationAdjustments, trailingOffsetSeconds);
				case PublishingModel.VerseIndexFormatType.CueSheet:
					// A cue sheet's INDEX lines only mark where each track starts; the last
					// track has no length of its own to record, so trailingOffsetSeconds
					// (which only ever affects the chapter's last entry) has nothing to apply to.
					return GetCueSheetContents(verseFiles, publishingModel.PublishingInfo, bookName, chapterNumber, outputPath,
						leadingOffsetSeconds, clipDurationAdjustments);
				default:
					throw new InvalidEnumArgumentException(nameof(publishingModel.VerseIndexFormat),
						(int)publishingModel.VerseIndexFormat, typeof(PublishingModel.VerseIndexFormatType));
			}
		}

		/// <param name="verseFiles">The chapter's clip WAV files, in the order they were joined</param>
		/// <param name="infoProvider">Supplies script/versification info for labeling</param>
		/// <param name="bookName">English Scripture book name (spelled out)</param>
		/// <param name="chapterNumber">1-based (0 represents the introduction)</param>
		/// <param name="outputPath">Destination path, used for the cue sheet's FILE line</param>
		/// <param name="leadingOffsetSeconds">The chapter's own leading-edge pause adjustment
		/// (seconds, positive = added, negative = removed); 0 if chapter pause is off</param>
		/// <param name="clipDurationAdjustments">The net adjustment applied to each clip's
		/// effective duration by clip/paragraph/section pause normalization, in the same order
		/// as <paramref name="verseFiles"/>; null if none was applied</param>
		/// <returns>The cue sheet's contents</returns>
		internal static string GetCueSheetContents(string[] verseFiles, IPublishingInfo infoProvider, string bookName,
			int chapterNumber, string outputPath, double leadingOffsetSeconds = 0,
			IReadOnlyList<double> clipDurationAdjustments = null)
		{
			var bldr = new StringBuilder();
			bldr.AppendFormat("FILE \"{0}\"", outputPath);
			bldr.AppendLine();

			var indexTime = TimeSpan.FromSeconds(leadingOffsetSeconds);

			for (int i = 0; i < verseFiles.Length; i++)
			{
				bldr.AppendLine($"  TRACK {(i + 1):000} AUDIO");
				//    "  TRACK 0" + (i + 1) + " AUDIO");
				//else
				//    "  TRACK " + (i + 1) + " AUDIO";
				bldr.AppendLine("	TITLE 00000-" + bookName + chapterNumber + "-tnnC001 ");
				// There is no real audio before file position 0: a trimmed chapter-leading-edge
				// adjustment can make indexTime negative for the very first verse, but that
				// must never be displayed as a negative timestamp. The running total used to
				// position later verses is unaffected -- only this display is clamped.
				bldr.AppendLine("	INDEX 01 " + (indexTime < TimeSpan.Zero ? TimeSpan.Zero : indexTime));

				// get the length of the block
				using (var b = new WaveFileReader(verseFiles[i]))
				{
					var wavLength = b.TotalTime.TotalSeconds + (clipDurationAdjustments?[i] ?? 0);

					// Update indexTime for the verse
					indexTime = indexTime.Add(TimeSpan.FromSeconds(wavLength));
				}
			}
			return bldr.ToString();
		}

		/// <param name="verseFiles">The chapter's clip WAV files, in the order they were joined</param>
		/// <param name="infoProvider">Supplies script/versification info for labeling</param>
		/// <param name="bookName">English Scripture book name (spelled out)</param>
		/// <param name="chapterNumber">1-based (0 represents the introduction)</param>
		/// <param name="phraseLevel">True for phrase-level labels, false for verse-level</param>
		/// <param name="leadingOffsetSeconds">The chapter's own leading-edge pause adjustment
		/// (seconds, positive = added, negative = removed); 0 if chapter pause is off</param>
		/// <param name="clipDurationAdjustments">The net adjustment applied to each clip's
		/// effective duration by clip/paragraph/section pause normalization, in the same order
		/// as <paramref name="verseFiles"/>; null if none was applied</param>
		/// <param name="trailingOffsetSeconds">The chapter's own trailing-edge pause adjustment
		/// (seconds, positive = added, negative = removed); 0 if chapter pause is off. Only
		/// affects the last label's end time.</param>
		/// <returns>The Audacity label file's contents</returns>
		internal static string GetAudacityLabelFileContents(string[] verseFiles, IPublishingInfo infoProvider,
			string bookName, int chapterNumber, bool phraseLevel, double leadingOffsetSeconds = 0,
			IReadOnlyList<double> clipDurationAdjustments = null, double trailingOffsetSeconds = 0)
		{
			var audacityLabelFileBuilder = new AudacityLabelFileBuilder(verseFiles, infoProvider, bookName, chapterNumber,
				phraseLevel, leadingOffsetSeconds, clipDurationAdjustments, trailingOffsetSeconds);
			return audacityLabelFileBuilder.ToString();
		}

		#region AudacityLabelFileBuilder class
		private class AudacityLabelFileBuilder
		{
			private readonly string[] verseFiles;
			private readonly IPublishingInfo infoProvider;
			private readonly string bookName;
			private readonly int chapterNumber;
			private readonly bool phraseLevel;
			private readonly double leadingOffsetSeconds;
			private readonly IReadOnlyList<double> clipDurationAdjustments;
			private readonly double trailingOffsetSeconds;
			private readonly StringBuilder bldr = new StringBuilder();
			private readonly Dictionary<string, int> headingCounters = new Dictionary<string, int>();

			private ScriptLine block;
			private double startTime, endTime;
			private string prevVerse = null;
			private double accumClipTimeFromPrevBlocks = 0.0;
			private string currentVerse = null;
			private string nextVerse;
			private int subPhrase = -1;

			public AudacityLabelFileBuilder(string[] verseFiles, IPublishingInfo infoProvider,
				string bookName, int chapterNumber, bool phraseLevel, double leadingOffsetSeconds = 0,
				IReadOnlyList<double> clipDurationAdjustments = null, double trailingOffsetSeconds = 0)
			{
				this.verseFiles = verseFiles;
				this.infoProvider = infoProvider;
				this.bookName = bookName;
				this.chapterNumber = chapterNumber;
				this.phraseLevel = phraseLevel;
				this.leadingOffsetSeconds = leadingOffsetSeconds;
				this.clipDurationAdjustments = clipDurationAdjustments;
				this.trailingOffsetSeconds = trailingOffsetSeconds;
			}

			public override string ToString()
			{
				WriteHeaderComments();

				startTime = endTime = leadingOffsetSeconds;

				for (int i = 0; i < verseFiles.Length; i++)
				{
					// get the length of the block
					double clipLength;
					// The chapter's own trailing-edge adjustment only ever applies to its last
					// block, since nothing in the chapter comes after it. It pads or trims
					// silence at the very end of the recording, after any real speech, so it
					// must not be folded into clipLength before that's used to interpolate
					// verse boundaries within an implicit bridge (see
					// MakeLabelsForApproximateVerseLocationsInBlock) -- only the chapter's
					// overall endTime and (for a non-bridge block) its own single label should
					// grow or shrink by it.
					double trailingOffsetForThisClip = i == verseFiles.Length - 1 ? trailingOffsetSeconds : 0;
					using (var b = new WaveFileReader(verseFiles[i]))
					{
						clipLength = b.TotalTime.TotalSeconds + (clipDurationAdjustments?[i] ?? 0);
						//update the endTime for the verse
						endTime += clipLength + trailingOffsetForThisClip;
					}

					// REVIEW: Use TryParse to avoid failure for extraneous filename?
					int lineNumber = Parse(GetFileNameWithoutExtension(verseFiles[i]));
					block = GetUnfilteredBlock(lineNumber);
					if (block == null)
						break;

					nextVerse = null;

					string label;
					if (block.Heading)
					{
						subPhrase = -1;
						label = GetHeadingBlockLabel();
					}
					else
					{
						if (chapterNumber == 0)
						{
							// Intro material
							subPhrase++;
							label = Empty;
						}
						else
						{
							ScriptLine nextBlock = null;
							if (i < verseFiles.Length - 1)
							{
								// Check next block
								int nextLineNumber = Parse(GetFileNameWithoutExtension(verseFiles[i + 1]));
								nextBlock = GetUnfilteredBlock(nextLineNumber);
								if (nextBlock != null)
								{
									nextVerse = nextBlock.CrossesVerseBreak
										? nextBlock.Verse.Substring(0, nextBlock.Verse.IndexOf('~'))
										: nextBlock.Verse;
								}
							}

							if (block.CrossesVerseBreak)
							{
								MakeLabelsForApproximateVerseLocationsInBlock(clipLength, trailingOffsetForThisClip);
								continue;
							}

							// Current block is a normal verse or explicit verse bridge
							currentVerse = block.Verse;

							if (nextBlock != null)
							{
								Debug.Assert(currentVerse != null);

								if (phraseLevel)
								{
									// If this is the same as the next verse but different from the previous one, start
									// a new sub-verse sequence.
									if (!nextBlock.Heading && prevVerse != currentVerse &&
										(currentVerse == nextBlock.Verse ||
										(nextBlock.CrossesVerseBreak &&
										currentVerse == nextBlock.Verse.Substring(0, nextBlock.Verse.IndexOf('~')))))
									{
										subPhrase = 0;
									}
								}
								else if (!nextBlock.Heading && currentVerse == nextVerse)
								{
									// Same verse number.
									// For verse-level highlighting, postpone appending until we have the whole verse.
									prevVerse = currentVerse;
									accumClipTimeFromPrevBlocks += endTime - startTime;
									continue;
								}
							}

							label = currentVerse;
							UpdateSubPhrase();
						}
					}

					AppendLabel(startTime, endTime, label);

					// update start time for the next verse
					startTime = endTime;
					prevVerse = currentVerse;
				}

				return bldr.ToString();
			}

			private ScriptLine GetUnfilteredBlock(int lineNumber)
			{
				try
				{
					return infoProvider.GetUnfilteredBlock(bookName, chapterNumber, lineNumber);
				}
				catch (Exception)
				{
					return null;
				}
			}

			private void MakeLabelsForApproximateVerseLocationsInBlock(double clipLength,
				double trailingOffsetSeconds = 0)
			{
				// Unless/until SAB can handle implicit verse bridges, we want to create a label
				// at approximately the right place (based on verse number offsets in text) for
				// each verse in the block.
				int ichVerse = 0;
				var verseOffsets = block.VerseOffsets.ToList();
				var textLen = block.Text.Length;
				verseOffsets.Add(textLen);
				int prevOffset = 0;
				double start = 0.0;
				for (int iVerseOffset = 0; iVerseOffset < verseOffsets.Count; iVerseOffset++)
				{
					var verseOffset = verseOffsets[iVerseOffset];
					int ichVerseLim = block.Verse.IndexOf('~', ichVerse);
					if (ichVerseLim == -1)
					{
						currentVerse = block.Verse.Substring(ichVerse);
					}
					else
					{
						Debug.Assert(ichVerseLim <= block.Verse.Length - 2);
						currentVerse = block.Verse.Substring(ichVerse, ichVerseLim - ichVerse);
						ichVerse = ichVerseLim + 1;
					}
					double end = FindEndOfVerse(clipLength, start, prevOffset, verseOffset, block.Text);
					// The trailing-edge adjustment (if any) pads or trims silence after all of
					// this block's recorded speech, so it only ever affects the very last
					// boundary, not the proportional interpolation of the boundaries before it.
					if (iVerseOffset == verseOffsets.Count - 1)
						end += trailingOffsetSeconds;
					if (phraseLevel || currentVerse != prevVerse || currentVerse != nextVerse)
					{
						if (!phraseLevel && currentVerse == nextVerse)
						{
							accumClipTimeFromPrevBlocks += end - start;
							prevVerse = currentVerse;
							continue;
						}
						UpdateSubPhrase();
						end += accumClipTimeFromPrevBlocks;
						AppendLabel(startTime + start, startTime + end, currentVerse);
					}
					prevVerse = currentVerse;
					start = end;
					prevOffset = verseOffset;
				}
				startTime = endTime - accumClipTimeFromPrevBlocks;
			}

			private string GetHeadingBlockLabel()
			{
				var headingType = block.HeadingType.TrimEnd('1', '2', '3', '4');

				if (headingType == kChapter || headingType == kMainTitle)
					return headingType;

				if (!headingCounters.TryGetValue(headingType, out var headingCounter))
					headingCounter = 1;
				else
					headingCounter++;

				headingCounters[headingType] = headingCounter;
				return headingType + headingCounter;
			}

			private double FindEndOfVerse(double clipLength, double start, int prevOffset, int verseOffset, string text)
			{
				double percentage = (verseOffset - prevOffset) / (double) text.Length;
				return start + clipLength * percentage;
			}

			private void UpdateSubPhrase()
			{
				if (subPhrase >= 0 && prevVerse == currentVerse)
					subPhrase++;
				// if (!block.Heading && currentVerse == prevVerseEnd)
				//    return 1;
				else if (subPhrase > 0 && prevVerse != currentVerse)
					subPhrase = -1;
				if (subPhrase == -1 && currentVerse == nextVerse)
					subPhrase = 0;
			}

			private void WriteHeaderComments()
			{
				var bibleInfo = infoProvider.VersificationInfo;
				var bookCode = bibleInfo.GetBookCode(bibleInfo.GetBookNumber(bookName))
					.ToUpperInvariant();
				bldr.AppendLine($"\\id {bookCode}");
				bldr.AppendLine($"\\{kChapter} {chapterNumber}");
				bldr.AppendLine("\\level " + (phraseLevel ? "phrase" : "verse"));
				if (phraseLevel)
					bldr.AppendLine("\\separators " + infoProvider.BlockBreakCharacters);
			}

			private void AppendLabel(double start, double end, string label)
			{
				// There is no real audio before file position 0: a trimmed chapter-leading-edge
				// adjustment can make the running start time negative for the very first
				// label, but that must never be displayed as a negative timestamp. The trim
				// isn't bounded by the first clip's own length: ffmpeg's silencedetect only
				// reports a silence_duration once silence is followed by real audio, so if the
				// first clip is itself (nearly) all silence, the reported span extends into the
				// next clip too, until real speech starts -- which can make end come out
				// negative, or less than the clamped start, too; clamp it to the same floor as
				// start.
				var clampedStart = Math.Max(0, start);
				var clampedEnd = Math.Max(clampedStart, end);
				var timeRange = clampedStart.ToString("0.######", CultureInfo.InvariantCulture) + "\t" +
						clampedEnd.ToString("0.######", CultureInfo.InvariantCulture) + "\t";
				bldr.AppendLine(timeRange + label + (subPhrase >= 0 ? ((char)('a' + subPhrase)).ToString() : Empty));
				accumClipTimeFromPrevBlocks = 0.0;
			}
		}
		#endregion //AudacityLabelFileBuilder class
	}
}
