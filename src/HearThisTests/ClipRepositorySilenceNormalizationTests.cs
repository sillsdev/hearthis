using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using HearThis.Properties;
using HearThis.Publishing;
using L10NSharp;
using NAudio.Wave;
using NUnit.Framework;
using SIL.IO;
using SIL.Media;
using SIL.Progress;
using static SIL.IO.FileLocationUtilities;

namespace HearThisTests
{
	/// <summary>
	/// Tests for ClipRepository's silence detection and adjustment methods.
	/// </summary>
	/// <remarks>
	/// GetDurationOfLeadingSilence and GetDurationOfTrailingSilence require FFmpeg from DistFiles.
	/// </remarks>
	[TestFixture]
	public class ClipRepositorySilenceNormalizationTests
	{
		private const double kToleranceInSeconds = 0.1;

		/// <summary>
		/// Disposable temp folder whose path is guaranteed to contain spaces.
		/// </summary>
		private sealed class TempFolderWithSpaces : IDisposable
		{
			public string Path { get; }

			public TempFolderWithSpaces()
			{
				Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
					"HearThis silence tests " + Guid.NewGuid());
				Directory.CreateDirectory(Path);
			}

			public void Dispose()
			{
				try { Directory.Delete(Path, true); }
				catch (IOException) { }
			}
		}

		[SetUp]
		public void SetUp()
		{
			LocalizationManager.StrictInitializationMode = false;
		}

		[Test]
		public void GetDurationOfLeadingSilence_ClipStartsWithSilence_ReturnsDurationOfThatSilence()
		{
			using (var wavFile = TempFile.WithExtension(".wav"))
			{
				ClipRepositoryTests.WriteWavFile(wavFile.Path, (1.0, true), (1.0, false));

				var duration = ClipRepository.GetDurationOfLeadingSilence(wavFile.Path,
					new StringBuilderProgress());

				Assert.That(duration, Is.EqualTo(1.0).Within(kToleranceInSeconds));
			}
		}

		[Test]
		public void GetDurationOfLeadingSilence_SourcePathContainsSpaces_ReturnsDurationOfLeadingSilence()
		{
			using (var folder = new TempFolderWithSpaces())
			{
				var wavPath = Path.Combine(folder.Path, "clip one.wav");
				ClipRepositoryTests.WriteWavFile(wavPath, (1.0, true), (1.0, false));

				var duration = ClipRepository.GetDurationOfLeadingSilence(wavPath,
					new StringBuilderProgress());

				Assert.That(duration, Is.EqualTo(1.0).Within(kToleranceInSeconds));
			}
		}

		[Test]
		public void GetDurationOfLeadingSilence_FFmpegLocationContainsSpaces_ReturnsDurationOfLeadingSilence()
		{
			// Tests the scenario where HearThis is installed at a nonstandard location whose path
			// contains spaces.
			var origFFmpegLocation = GetFileDistributedWithApplication("FFmpeg", "ffmpeg.exe");
			using (var folder = new TempFolderWithSpaces())
			using (var wavFile = TempFile.WithExtension(".wav"))
			{
				var ffmpegCopy = Path.Combine(folder.Path, "ffmpeg.exe");
				File.Copy(origFFmpegLocation, ffmpegCopy);
				ClipRepositoryTests.WriteWavFile(wavFile.Path, (1.0, true), (1.0, false));
				try
				{
					FFmpegRunner.FFmpegLocation = ffmpegCopy;

					var duration = ClipRepository.GetDurationOfLeadingSilence(wavFile.Path,
						new StringBuilderProgress());

					Assert.That(duration, Is.EqualTo(1.0).Within(kToleranceInSeconds));
				}
				finally
				{
					FFmpegRunner.FFmpegLocation = origFFmpegLocation;
				}
			}
		}

		[Test]
		public void GetDurationOfLeadingSilence_ClipStartsWithSoundButHasMidClipPause_ReturnsZero()
		{
			using (var wavFile = TempFile.WithExtension(".wav"))
			{
				ClipRepositoryTests.WriteWavFile(wavFile.Path, (0.75, false), (0.5, true), (0.75, false));

				var duration = ClipRepository.GetDurationOfLeadingSilence(wavFile.Path,
					new StringBuilderProgress());

				Assert.That(duration, Is.EqualTo(0),
					"A pause in the middle of a clip that starts with sound must not be " +
					"reported as leading silence");
			}
		}

		[Test]
		public void GetDurationOfLeadingSilence_ClipStartsWithBriefBlipBeforeLongSilence_ReturnsDurationOfThatSilence()
		{
			// A brief (15ms) sound at the very start -- the sort of mechanical/incidental noise a
			// mic can pick up right as recording starts -- must still be tolerated as part of the
			// clip's leading silence, so the whole thing (blip included) remains eligible for
			// trimming down to a pause's maximum.
			using (var wavFile = TempFile.WithExtension(".wav"))
			{
				ClipRepositoryTests.WriteWavFile(wavFile.Path, (0.015, false), (1.0, true), (0.5, false));

				var duration = ClipRepository.GetDurationOfLeadingSilence(wavFile.Path,
					new StringBuilderProgress());

				Assert.That(duration, Is.EqualTo(1.0).Within(kToleranceInSeconds));
			}
		}

		[Test]
		public void GetDurationOfLeadingSilence_ClipStartsWithLongerBlipBeforeLongSilence_ReturnsZero()
		{
			// An 80ms sound before a long silence is long enough that it could plausibly be real,
			// deliberate speech rather than an incidental noise, so it must not be swallowed into
			// the leading silence -- doing so would let a later trim delete it along with the
			// silence that follows it.
			using (var wavFile = TempFile.WithExtension(".wav"))
			{
				ClipRepositoryTests.WriteWavFile(wavFile.Path, (0.08, false), (1.0, true), (0.5, false));

				var duration = ClipRepository.GetDurationOfLeadingSilence(wavFile.Path,
					new StringBuilderProgress());

				Assert.That(duration, Is.EqualTo(0),
					"A clip starting with content long enough to plausibly be real speech must " +
					"not be reported as leading silence");
			}
		}

		[Test]
		public void GetDurationOfTrailingSilence_SourcePathContainsSpaces_ReturnsDurationOfTrailingSilence()
		{
			using (var folder = new TempFolderWithSpaces())
			{
				var wavPath = Path.Combine(folder.Path, "clip two.wav");
				ClipRepositoryTests.WriteWavFile(wavPath, (1.0, false), (1.0, true));

				var duration = ClipRepository.GetDurationOfTrailingSilence(wavPath,
					new StringBuilderProgress());

				Assert.That(duration, Is.EqualTo(1.0).Within(kToleranceInSeconds));
				Assert.That(wavPath, Does.Exist, "Source clip must survive the measurement");
			}
		}

		// The three silence-related settings are application-scoped, so the generated properties
		// have no setter; these tests go through the indexer instead.
		#region Settings-backed silence-detection thresholds (sanity bounds)
		[Test]
		public void MaxStartOfLeadingSilence_SettingAboveSaneUpperBound_ClampsToUpperBound()
		{
			// A hand-edited settings file has no UI validation -- an absurdly large value must
			// not be allowed to turn into "treat anything as leading silence, no matter how long."
			var original = Settings.Default.MaxLeadingSilenceBlipSeconds;
			try
			{
				Settings.Default["MaxLeadingSilenceBlipSeconds"] = 5.0;

				Assert.That(ClipRepository.MaxStartOfLeadingSilence, Is.EqualTo(0.2));
			}
			finally
			{
				Settings.Default["MaxLeadingSilenceBlipSeconds"] = original;
			}
		}

		[Test]
		public void MaxStartOfLeadingSilence_SettingBelowSaneLowerBound_ClampsToLowerBound()
		{
			var original = Settings.Default.MaxLeadingSilenceBlipSeconds;
			try
			{
				Settings.Default["MaxLeadingSilenceBlipSeconds"] = -1.0;

				Assert.That(ClipRepository.MaxStartOfLeadingSilence, Is.EqualTo(0));
			}
			finally
			{
				Settings.Default["MaxLeadingSilenceBlipSeconds"] = original;
			}
		}

		[Test]
		public void SilenceDetectFilter_NoiseFloorBelowSaneLowerBound_ClampsToLowerBound()
		{
			var original = Settings.Default.SilenceDetectionNoiseFloorDb;
			try
			{
				Settings.Default["SilenceDetectionNoiseFloorDb"] = -200.0;

				Assert.That(ClipRepository.SilenceDetectFilter, Does.Contain("noise=-70dB"));
			}
			finally
			{
				Settings.Default["SilenceDetectionNoiseFloorDb"] = original;
			}
		}

		[Test]
		public void SilenceDetectFilter_NoiseFloorAboveSaneUpperBound_ClampsToUpperBound()
		{
			var original = Settings.Default.SilenceDetectionNoiseFloorDb;
			try
			{
				Settings.Default["SilenceDetectionNoiseFloorDb"] = 0.0;

				Assert.That(ClipRepository.SilenceDetectFilter, Does.Contain("noise=-15dB"));
			}
			finally
			{
				Settings.Default["SilenceDetectionNoiseFloorDb"] = original;
			}
		}

		[Test]
		public void SilenceDetectFilter_MinDurationAboveSaneUpperBound_ClampsToUpperBound()
		{
			var original = Settings.Default.SilenceDetectionMinDurationSeconds;
			try
			{
				Settings.Default["SilenceDetectionMinDurationSeconds"] = 100.0;

				Assert.That(ClipRepository.SilenceDetectFilter, Does.Contain("d=2"));
			}
			finally
			{
				Settings.Default["SilenceDetectionMinDurationSeconds"] = original;
			}
		}

		[Test]
		public void SilenceDetectFilter_MinDurationBelowSaneLowerBound_ClampsToLowerBound()
		{
			var original = Settings.Default.SilenceDetectionMinDurationSeconds;
			try
			{
				Settings.Default["SilenceDetectionMinDurationSeconds"] = 0.0;

				Assert.That(ClipRepository.SilenceDetectFilter, Does.Contain("d=0.01"));
			}
			finally
			{
				Settings.Default["SilenceDetectionMinDurationSeconds"] = original;
			}
		}

		[Test]
		public void MaxStartOfLeadingSilence_SettingIsNaN_FallsBackToShippedDefault()
		{
			// NaN defeats the Math.Min/Math.Max clamp (every comparison against NaN is false),
			// so without an explicit check it would pass through unclamped.
			var original = Settings.Default.MaxLeadingSilenceBlipSeconds;
			try
			{
				Settings.Default["MaxLeadingSilenceBlipSeconds"] = double.NaN;

				Assert.That(ClipRepository.MaxStartOfLeadingSilence, Is.EqualTo(0.03));
			}
			finally
			{
				Settings.Default["MaxLeadingSilenceBlipSeconds"] = original;
			}
		}

		[Test]
		public void SilenceDetectFilter_NoiseFloorIsNaN_FallsBackToShippedDefault()
		{
			var original = Settings.Default.SilenceDetectionNoiseFloorDb;
			try
			{
				Settings.Default["SilenceDetectionNoiseFloorDb"] = double.NaN;

				Assert.That(ClipRepository.SilenceDetectFilter, Does.Contain("noise=-35dB"));
			}
			finally
			{
				Settings.Default["SilenceDetectionNoiseFloorDb"] = original;
			}
		}

		[Test]
		public void SilenceDetectFilter_MinDurationIsNaN_FallsBackToShippedDefault()
		{
			var original = Settings.Default.SilenceDetectionMinDurationSeconds;
			try
			{
				Settings.Default["SilenceDetectionMinDurationSeconds"] = double.NaN;

				Assert.That(ClipRepository.SilenceDetectFilter, Does.Contain("d=0.05"));
			}
			finally
			{
				Settings.Default["SilenceDetectionMinDurationSeconds"] = original;
			}
		}
		#endregion

		[Test]
		public void ParseDurationOfLeadingSilence_SilenceStartsAtZero_ReturnsReportedDuration()
		{
			var output = "[silencedetect @ 000001c8] silence_start: 0\r\n" +
				"[silencedetect @ 000001c8] silence_end: 1.00002 | silence_duration: 1.00002\r\n";

			Assert.That(ClipRepository.ParseDurationOfLeadingSilence(output),
				Is.EqualTo(1.00002).Within(0.000001));
		}

		[Test]
		public void ParseDurationOfLeadingSilence_FirstSilenceStartsMidClip_ReturnsZero()
		{
			var output = "[silencedetect @ 000001c8] silence_start: 0.75\r\n" +
				"[silencedetect @ 000001c8] silence_end: 1.25 | silence_duration: 0.5\r\n";

			Assert.That(ClipRepository.ParseDurationOfLeadingSilence(output), Is.EqualTo(0));
		}

		[Test]
		public void ParseDurationOfLeadingSilence_SilenceStartsWithinBlipTolerance_ReturnsReportedDuration()
		{
			var output = "[silencedetect @ 000001c8] silence_start: 0.02\r\n" +
				"[silencedetect @ 000001c8] silence_end: 1.02 | silence_duration: 1\r\n";

			Assert.That(ClipRepository.ParseDurationOfLeadingSilence(output),
				Is.EqualTo(1).Within(0.000001));
		}

		[Test]
		public void ParseDurationOfLeadingSilence_SilenceStartsJustPastBlipTolerance_ReturnsZero()
		{
			// Matches a real-world report: 80ms of speech, then a second of silence. FFmpeg
			// reports silence_start: 0.08, which must not be close enough to the file's edge to
			// count as leading silence.
			var output = "[silencedetect @ 000001c8] silence_start: 0.08\r\n" +
				"[silencedetect @ 000001c8] silence_end: 1.08 | silence_duration: 1\r\n";

			Assert.That(ClipRepository.ParseDurationOfLeadingSilence(output), Is.EqualTo(0));
		}

		[Test]
		public void ParseDurationOfLeadingSilence_NoSilenceReported_ReturnsZero()
		{
			var output = "size=N/A time=00:00:02.00 bitrate=N/A speed= 214x\r\n";

			Assert.That(ClipRepository.ParseDurationOfLeadingSilence(output), Is.EqualTo(0));
		}

		[Test]
		public void ParseDurationOfLeadingSilence_CommaDecimalSeparatorCulture_ParsesFFmpegOutputAsInvariant()
		{
			var output = "[silencedetect @ 000001c8] silence_start: 0\r\n" +
				"[silencedetect @ 000001c8] silence_end: 1.00002 | silence_duration: 1.00002\r\n";

			var origCulture = Thread.CurrentThread.CurrentCulture;
			try
			{
				Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");

				Assert.That(ClipRepository.ParseDurationOfLeadingSilence(output),
					Is.EqualTo(1.00002).Within(0.000001));
			}
			finally
			{
				Thread.CurrentThread.CurrentCulture = origCulture;
			}
		}

		[Test]
		public void AddSilence_AtStartAndEnd_PreservesAudioAndFormat()
		{
			using (var folder = new TempFolderWithSpaces())
			{
				var sourcePath = Path.Combine(folder.Path, "source.wav");
				var destPath = Path.Combine(folder.Path, "dest.wav");
				ClipRepositoryTests.WriteWavFile(sourcePath, (1.0, false));

				ClipRepository.AddSilence(sourcePath, destPath, 0.3, 0.2);

				Assert.That(ClipRepositoryTests.GetWavDurationInSeconds(destPath),
					Is.EqualTo(1.5).Within(kSampleToleranceInSeconds));
				Assert.That(GetFirstNonSilentSampleTime(destPath),
					Is.EqualTo(0.3).Within(kSignalDetectionToleranceInSeconds));
				Assert.That(GetLastNonSilentSampleTime(destPath),
					Is.EqualTo(1.3).Within(kSignalDetectionToleranceInSeconds));

				using (var reader = new WaveFileReader(destPath))
				{
					// The padded file must stay in the source's own format; using some other
					// format would require a later conversion back that can subtly change the
					// clip's level.
					Assert.That(reader.WaveFormat.Channels, Is.EqualTo(1));
					Assert.That(reader.WaveFormat.SampleRate, Is.EqualTo(44100));
				}
			}
		}

		[Test]
		public void AddSilence_NeverModifiesSourceFile()
		{
			using (var folder = new TempFolderWithSpaces())
			{
				var sourcePath = Path.Combine(folder.Path, "source.wav");
				var destPath = Path.Combine(folder.Path, "dest.wav");
				ClipRepositoryTests.WriteWavFile(sourcePath, (0.5, false));
				var originalBytes = File.ReadAllBytes(sourcePath);

				ClipRepository.AddSilence(sourcePath, destPath, 0.2, 0.1);

				Assert.That(File.ReadAllBytes(sourcePath), Is.EqualTo(originalBytes));
			}
		}

		[Test]
		public void RemoveLeadingSilence_ThinMargin_TrimsRequestedAmountWithoutCuttingAudio()
		{
			using (var folder = new TempFolderWithSpaces())
			{
				var sourcePath = Path.Combine(folder.Path, "source.wav");
				var destPath = Path.Combine(folder.Path, "dest.wav");
				// Only 25ms separates the requested trim from the start of the tone, so even a
				// small rounding error in the amount actually removed would cut into it.
				ClipRepositoryTests.WriteWavFile(sourcePath, (0.5, true), (2.0, false));

				ClipRepository.RemoveLeadingSilence(sourcePath, destPath, 0.475);

				Assert.That(ClipRepositoryTests.GetWavDurationInSeconds(destPath),
					Is.EqualTo(2.5 - 0.475).Within(kSampleToleranceInSeconds));
				Assert.That(GetFirstNonSilentSampleTime(destPath),
					Is.EqualTo(0.025).Within(kSignalDetectionToleranceInSeconds));
			}
		}

		[Test]
		public void RemoveTrailingSilence_ThinMargin_TrimsRequestedAmountWithoutCuttingAudio()
		{
			using (var folder = new TempFolderWithSpaces())
			{
				var sourcePath = Path.Combine(folder.Path, "source.wav");
				var destPath = Path.Combine(folder.Path, "dest.wav");
				ClipRepositoryTests.WriteWavFile(sourcePath, (2.0, false), (0.5, true));

				ClipRepository.RemoveTrailingSilence(sourcePath, destPath, 0.475);

				Assert.That(ClipRepositoryTests.GetWavDurationInSeconds(destPath),
					Is.EqualTo(2.5 - 0.475).Within(kSampleToleranceInSeconds));
				// The tone runs right up to 2.0s and only silence follows it, so trimming must
				// leave that boundary exactly where it was rather than eating into the tone.
				Assert.That(GetLastNonSilentSampleTime(destPath),
					Is.EqualTo(2.0).Within(kSignalDetectionToleranceInSeconds));
			}
		}

		[Test]
		public void RemoveLeadingSilence_RequestedTimeFallsBetweenSamples_RoundsDownRatherThanUp()
		{
			using (var folder = new TempFolderWithSpaces())
			{
				var sourcePath = Path.Combine(folder.Path, "source.wav");
				var destPath = Path.Combine(folder.Path, "dest.wav");
				ClipRepositoryTests.WriteWavFile(sourcePath, (1.0, false));

				// Exactly 10.5 sample periods: a boundary that falls between two samples must
				// never remove the 11th, since that would take out audio beyond what was asked
				// for; rounding down to 10 only ever leaves a little extra behind instead.
				const double samplesToRemove = 10.5;
				var time = samplesToRemove / 44100;

				ClipRepository.RemoveLeadingSilence(sourcePath, destPath, time);

				var actualSamplesRemoved =
					(ClipRepositoryTests.GetWavDurationInSeconds(sourcePath) -
						ClipRepositoryTests.GetWavDurationInSeconds(destPath)) * 44100;
				Assert.That(actualSamplesRemoved, Is.EqualTo(10).Within(0.01));
			}
		}

		[Test]
		public void RemoveLeadingSilence_NeverModifiesSourceFile()
		{
			using (var folder = new TempFolderWithSpaces())
			{
				var sourcePath = Path.Combine(folder.Path, "source.wav");
				var destPath = Path.Combine(folder.Path, "dest.wav");
				ClipRepositoryTests.WriteWavFile(sourcePath, (0.5, true), (1.0, false));
				var originalBytes = File.ReadAllBytes(sourcePath);

				ClipRepository.RemoveLeadingSilence(sourcePath, destPath, 0.3);

				Assert.That(File.ReadAllBytes(sourcePath), Is.EqualTo(originalBytes));
			}
		}

		[Test]
		public void RemoveTrailingSilence_NeverModifiesSourceFile()
		{
			using (var folder = new TempFolderWithSpaces())
			{
				var sourcePath = Path.Combine(folder.Path, "source.wav");
				var destPath = Path.Combine(folder.Path, "dest.wav");
				ClipRepositoryTests.WriteWavFile(sourcePath, (1.0, false), (0.5, true));
				var originalBytes = File.ReadAllBytes(sourcePath);

				ClipRepository.RemoveTrailingSilence(sourcePath, destPath, 0.3);

				Assert.That(File.ReadAllBytes(sourcePath), Is.EqualTo(originalBytes));
			}
		}

		private const double kSampleToleranceInSeconds = 1.0 / 44100;

		// Detecting a tone's first/last non-silent sample via an amplitude threshold lags the
		// true PCM boundary by about a sample (a sine wave starts at zero), so assertions that
		// locate a boundary that way need a looser tolerance than ones that just compare
		// sample-accurate durations.
		private const double kSignalDetectionToleranceInSeconds = 3.0 / 44100;

		private static double GetFirstNonSilentSampleTime(string path, float threshold = 0.01f)
		{
			using (var reader = new WaveFileReader(path))
			{
				float[] frame;
				var i = 0;
				while ((frame = reader.ReadNextSampleFrame()) != null)
				{
					if (frame.Any(s => Math.Abs(s) > threshold))
						return (double)i / reader.WaveFormat.SampleRate;
					i++;
				}
				return double.NaN;
			}
		}

		private static double GetLastNonSilentSampleTime(string path, float threshold = 0.01f)
		{
			using (var reader = new WaveFileReader(path))
			{
				float[] frame;
				var i = 0;
				var lastNonSilent = -1;
				while ((frame = reader.ReadNextSampleFrame()) != null)
				{
					if (frame.Any(s => Math.Abs(s) > threshold))
						lastNonSilent = i;
					i++;
				}
				return (lastNonSilent + 1.0) / reader.WaveFormat.SampleRate;
			}
		}

	}
}
