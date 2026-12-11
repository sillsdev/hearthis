using System;
using System.IO;
using HearThis.Publishing;
using L10NSharp;
using NUnit.Framework;
using SIL.Progress;

namespace HearThisTests
{
	[TestFixture]
	public class AudiBibleEncoderTests
	{
		[SetUp]
		public void SetUp()
		{
			LocalizationManager.StrictInitializationMode = false;
		}

		[Test]
		public void Encode_SourcePathContainsSpaces_ProducesOutputFile()
		{
			var folder = Path.Combine(Path.GetTempPath(), "HearThis AudiBible test " + Guid.NewGuid());
			Directory.CreateDirectory(folder);
			try
			{
				var sourcePath = Path.Combine(folder, "chapter one.wav");
				ClipRepositorySilenceDetectionTests.WriteWavFile(sourcePath, (1.0, false));
				var destPathWithoutExtension = Path.Combine(folder, "output");
				var progress = new StringBuilderProgress();

				new AudiBibleEncoder().Encode(sourcePath, destPathWithoutExtension, progress, 600);

				Assert.That(destPathWithoutExtension + ".wav", Does.Exist);
			}
			finally
			{
				Directory.Delete(folder, true);
			}
		}
	}
}
