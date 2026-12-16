// --------------------------------------------------------------------------------------------
#region // Copyright (c) 2011-2026, SIL Global.
// <copyright from='2011' to='2026' company='SIL Global'>
//		Copyright (c) 2011-2026, SIL Global.
//
//		Distributable under the terms of the MIT License (https://sil.mit-license.org/)
// </copyright>
#endregion
// --------------------------------------------------------------------------------------------
using HearThis.Properties;
using HearThis.Script;
using HearThis.UI;
using L10NSharp;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using static HearThis.SafeSettings;

namespace HearThis.Publishing
{
	public partial class PublishDialog : Form, ILocalizable
	{
		private readonly bool _checkForProblemsBeforePublishing;
		private readonly PublishingModel _model;
		private readonly IScrProjectSettings _scrProjectSettings;
		private readonly bool _projectHasNestedQuotes;
		private readonly bool _projectTracksParagraphStarts;

		private enum State
		{
			InitialDisplay,
			Working,
			Success,
			Failure
		}

		private State _state = State.InitialDisplay;
		private BackgroundWorker _worker;

		private const char kAudioFormatRadioPrefix = '_';
		private const string kAudioFormatRadioSuffix = "Radio";

		/// <summary>
		/// Designer-default values for each pause Min/Max NumericUpDown, captured before
		/// any saved-model value overwrites them. Used to floor how far a downstream
		/// (broader-scope) tier's unsettled (checkbox-unchecked) value is allowed to be
		/// pulled back down when an upstream (narrower-scope) tier's value is reduced.
		/// </summary>
		/// <remarks>
		/// The Designer literals are manually kept in sync with <see cref="PauseData.Defaults"/>
		/// since the Designer file can't reference that type.
		/// <see cref="AllPauseRows_DesignerDefaults_MatchSpecTable"/> ensures they stay in sync.
		/// </remarks>
		private readonly Dictionary<NumericUpDown, decimal> _designerDefaultValue = new Dictionary<NumericUpDown, decimal>();

		public PublishDialog(Project project, bool checkForProblemsBeforePublishing)
		{
			_checkForProblemsBeforePublishing = checkForProblemsBeforePublishing;
			InitializeComponent();

			foreach (var nud in new[] {
				_numericClipPauseMin, _numericClipPauseMax,
				_numericParagraphPauseMin, _numericParagraphPauseMax,
				_numericSectionPauseMin, _numericSectionPauseMax,
				_numericChapterPauseMin, _numericChapterPauseMax })
			{
				_designerDefaultValue[nud] = nud.Value;
			}

			if (ReallyDesignMode)
				return;

			_scrProjectSettings = project.ScrProjectSettings;
			_projectHasNestedQuotes = project.HasNestedQuotes;
			_projectTracksParagraphStarts = project.TracksParagraphStarts;

			_model = new PublishingModel(project);
			_model.AudioNormalizationSettingsSaved += (s, e) => project.SaveProjectSettings();
			_logBox.ShowDetailsMenuItem = true;
			_logBox.ShowCopyToClipboardMenuItem = true;

			var publishAudioRadioBtnName = kAudioFormatRadioPrefix +
				Get(() => Settings.Default.PublishAudioFormat) +
				kAudioFormatRadioSuffix;
			var defaultAudioFormat = _tableLayoutPanelAudioFormat.Controls.OfType<RadioButton>()
				.FirstOrDefault(b => b.Name == publishAudioRadioBtnName);
			if (defaultAudioFormat != null)
				defaultAudioFormat.Checked = true;

			var verseIndexStyle = Get(() => Settings.Default.PublishVerseIndexFormat);
			if (verseIndexStyle == _includePhraseLevelLabels.Name)
			{
				_audacityLabelFile.Checked = true;
				_includePhraseLevelLabels.Enabled = true;
				_includePhraseLevelLabels.Checked = true;
			}
			else
			{
				var defaultVerseIndexFormat =
					_tableLayoutPanelVerseIndexFormat.Controls.OfType<RadioButton>()
						.FirstOrDefault(b => b.Name == verseIndexStyle);
				if (defaultVerseIndexFormat != null)
					defaultVerseIndexFormat.Checked = true;
				else if (defaultAudioFormat == null)
					// No saved audio format preference, so the currently checked
					// format radio is just whatever the designer defaults to (not
					// a saved user choice), and there's no saved verse-index
					// preference either. Apply the suggested SAB + Audacity Label
					// File pairing.
					DefaultToProducingLabelFilesForSAB(this, EventArgs.Empty);
			}

			_none.Tag = PublishingModel.VerseIndexFormatType.None;
			_cueSheet.Tag = PublishingModel.VerseIndexFormatType.CueSheet;
			_audacityLabelFile.Tag = PublishingModel.VerseIndexFormatType.AudacityLabelFileVerseLevel;

			_rdoCurrentBook.Checked = _model.PublishOnlyCurrentBook;

			_chkNoiseReduction.Checked = _model.ReduceNoise;
			_chkNormalizeVolume.Checked = _model.NormalizeVolume;
			if (_model.ClipPause != null)
			{
				_chkClipPauses.Checked = _model.ClipPause.Apply;
				_numericClipPauseMin.Value = (decimal)_model.ClipPause.Min;
				_numericClipPauseMax.Value = (decimal)_model.ClipPause.Max;
			}
			if (_model.ParagraphPause != null)
			{
				_chkParagraphPauses.Checked = _model.ParagraphPause.Apply;
				_numericParagraphPauseMin.Value = (decimal)_model.ParagraphPause.Min;
				_numericParagraphPauseMax.Value = (decimal)_model.ParagraphPause.Max;
			}

			// If the project's script provider can't tell us where paragraphs start,
			// this feature can never take effect (see Project.TracksParagraphStarts).
			// Disable the controls and force the checkbox off so a stale saved
			// "Apply=true" setting can't silently persist.
			if (!_projectTracksParagraphStarts)
			{
				_chkParagraphPauses.Checked = false;
				_chkParagraphPauses.Enabled = false;
				_numericParagraphPauseMin.Enabled = false;
				_numericParagraphPauseMax.Enabled = false;
				_lblMinimumParagraphPause.Enabled = false;
				_lblMaximumParagraphPause.Enabled = false;

				var paragraphPauseUnavailableTip = LocalizationManager.GetString("PublishDialog.ParagraphPauseUnavailable",
					"This option isn't available for this project because the underlying " +
					"script data doesn't currently include paragraph-boundary information.");
				_toolTip.SetToolTip(_chkParagraphPauses, paragraphPauseUnavailableTip);
				_toolTip.SetToolTip(_lblMinimumParagraphPause, paragraphPauseUnavailableTip);
				_toolTip.SetToolTip(_lblMaximumParagraphPause, paragraphPauseUnavailableTip);
				_toolTip.SetToolTip(_numericParagraphPauseMin, paragraphPauseUnavailableTip);
				_toolTip.SetToolTip(_numericParagraphPauseMax, paragraphPauseUnavailableTip);
			}
			if (_model.SectionPause != null)
			{
				_chkSectionPauses.Checked = _model.SectionPause.Apply;
				_numericSectionPauseMin.Value = (decimal)_model.SectionPause.Min;
				_numericSectionPauseMax.Value = (decimal)_model.SectionPause.Max;
			}
			if (_model.ChapterPause != null)
			{
				_chkChapterPauses.Checked = _model.ChapterPause.Apply;
				_numericChapterPauseMin.Value = (decimal)_model.ChapterPause.Min;
				_numericChapterPauseMax.Value = (decimal)_model.ChapterPause.Max;
			}
			if (_model.PostHeadingPause != null)
			{
				_chkPostHeadingPauses.Checked = _model.PostHeadingPause.Apply;
				_numericPostHeadingPauseMin.Value = (decimal)_model.PostHeadingPause.Min;
				_numericPostHeadingPauseMax.Value = (decimal)_model.PostHeadingPause.Max;
			}
			_toolTip.SetToolTip(_chkPostHeadingPauses, LocalizationManager.GetString(
				"PublishDialog.PostHeadingPauseToolTip",
				"Applies after a chapter announcement, section heading, or title, before the following content starts."));

			UpdateDisplay();

			Program.RegisterLocalizable(this);
			HandleStringsLocalized();
		}

		public void HandleStringsLocalized()
		{
			_rdoCurrentBook.Text = string.Format(_rdoCurrentBook.Text, _model.PublishingInfo.CurrentBookName);
			_audacityLabelFile.Text = string.Format(_audacityLabelFile.Text, _scrAppBuilderRadio.Text, "Audacity");
		}

		private bool ReallyDesignMode =>
			DesignMode || GetService(typeof(IDesignerHost)) != null ||
			LicenseManager.UsageMode == LicenseUsageMode.Designtime;

		public bool ShowProblems { get; private set; }

		private void UpdateDisplay(State state)
		{
			_state = state;
			UpdateDisplay();
		}

		private void UpdateDisplay()
		{
			switch (_state)
			{
				case State.InitialDisplay:
					_destinationLabel.Text = _model.PublishThisProjectPath;
					break;
				case State.Working:
					_publishButton.Enabled = false;
					_changeDestinationLink.Enabled = false;
					_tableLayoutPanelAudioFormat.Enabled = false;
					_tableLayoutPanelVerseIndexFormat.Enabled = false;
					_tableLayoutPanelBooksToPublish.Enabled = false;
					_tableLayoutPanelAudioNormalization.Enabled = false;
					break;
				case State.Success:
				case State.Failure:
					_cancelButton.Text = LocalizationManager.GetString("PublishDialog.Close", "&Close",
						"Cancel Button text changes to this after publishing.");
					_openFolderLink.Text = _model.PublishThisProjectPath;
					_openFolderLink.Visible = true;
					break;
				default:
					throw new ArgumentOutOfRangeException();
			}
		}

		private void _publishButton_Click(object sender, EventArgs e)
		{
			_model.AudioFormat =
				_tableLayoutPanelAudioFormat.Controls.OfType<RadioButton>().Single(b => b.Checked).Name.
					TrimStart(kAudioFormatRadioPrefix).Replace(kAudioFormatRadioSuffix, string.Empty);

			if (_includePhraseLevelLabels.Checked)
			{
				Set(() => Settings.Default.PublishVerseIndexFormat = _includePhraseLevelLabels.Name);
				_model.VerseIndexFormat = PublishingModel.VerseIndexFormatType.AudacityLabelFilePhraseLevel;
			}
			else
			{
				var selectedVerseIndexButton =
					_tableLayoutPanelVerseIndexFormat.Controls.OfType<RadioButton>().Single(b => b.Checked);
				Set(() => Settings.Default.PublishVerseIndexFormat = selectedVerseIndexButton.Name);
				_model.VerseIndexFormat = (PublishingModel.VerseIndexFormatType)selectedVerseIndexButton.Tag;
			}

			_model.PublishOnlyCurrentBook = _rdoCurrentBook.Checked;

			// Save audio post-processing choices
			_model.NormalizeVolume = _chkNormalizeVolume.Checked;
			_model.ReduceNoise = _chkNoiseReduction.Checked;
			_model.ClipPause = new PauseData(_chkClipPauses.Checked, Decimal.ToDouble(_numericClipPauseMin.Value), Decimal.ToDouble(_numericClipPauseMax.Value));
			_model.ParagraphPause = new PauseData(_chkParagraphPauses.Checked, Decimal.ToDouble(_numericParagraphPauseMin.Value), Decimal.ToDouble(_numericParagraphPauseMax.Value));
			_model.SectionPause = new PauseData(_chkSectionPauses.Checked, Decimal.ToDouble(_numericSectionPauseMin.Value), Decimal.ToDouble(_numericSectionPauseMax.Value));
			_model.ChapterPause = new PauseData(_chkChapterPauses.Checked, Decimal.ToDouble(_numericChapterPauseMin.Value), Decimal.ToDouble(_numericChapterPauseMax.Value));
			_model.PostHeadingPause = new PauseData(_chkPostHeadingPauses.Checked, Decimal.ToDouble(_numericPostHeadingPauseMin.Value), Decimal.ToDouble(_numericPostHeadingPauseMax.Value));

			if (_checkForProblemsBeforePublishing &&
				_model.BooksToExportHaveProblemsNeedingAttention()
				&& DoesUserWantToSeeProblems())
			{
				ShowProblems = true;
				Close();
				return;
			}

			UpdateDisplay(State.Working);
			_worker = new BackgroundWorker();
			_worker.DoWork += _worker_DoWork;
			_worker.RunWorkerCompleted += _worker_RunWorkerCompleted;
			_worker.WorkerSupportsCancellation = true;
			_worker.RunWorkerAsync();
		}

		private bool DoesUserWantToSeeProblems()
		{
			var msg = LocalizationManager.GetString("PublishDialog.ProblemsNeedingAttention",
				"There are potential problems with one or more of the recordings that you are about to export. " +
				"(For example, a clip might not match the current version of the text.) Would you like to " +
				"look at the problems before exporting?");
			return MessageBox.Show(this, msg, ProductName, MessageBoxButtons.YesNo, MessageBoxIcon.Exclamation,
				MessageBoxDefaultButton.Button1) == DialogResult.Yes;
		}

		private void _worker_RunWorkerCompleted(object sender, RunWorkerCompletedEventArgs e)
		{
			UpdateDisplay();
		}

		private void _worker_DoWork(object sender, DoWorkEventArgs e)
		{
			_state = _model.Publish(_logBox) ? State.Success : State.Failure;
		}

		private void _openFolderLink_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
		{
			Process.Start(_model.PublishThisProjectPath);
		}

		private void _cancelButton_Click(object sender, EventArgs e)
		{
			if (_worker == null || !_worker.IsBusy)
			{
				Close();
				return;
			}

			_logBox.CancelRequested = true;

			_worker?.CancelAsync();
		}

		private void _changeDestinationLink_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
		{
			using (var dlg = new FolderBrowserDialog())
			{
				dlg.SelectedPath = _model.PublishRootPath;
				if (dlg.ShowDialog() == DialogResult.OK)
				{
					_model.PublishRootPath = dlg.SelectedPath;
					UpdateDisplay();
				}
			}
		}

		private void DefaultToProducingLabelFilesForSAB(object sender, EventArgs e)
		{
			if (_scrAppBuilderRadio.Checked)
				_audacityLabelFile.Checked = true;
		}

		private void _audacityLabelFile_CheckedChanged(object sender, EventArgs e)
		{
			_includePhraseLevelLabels.Enabled = _audacityLabelFile.Checked;
			if (!_includePhraseLevelLabels.Enabled)
				_includePhraseLevelLabels.Checked = false;
		}

		protected override void OnShown(EventArgs e)
		{
			base.OnShown(e);
			WarnAboutConflictBetweenQuoteBreakingAndSAB();
		}

		private void _includePhraseLevelLabels_CheckedChanged(object sender, EventArgs e)
		{
			if (IsHandleCreated)
				WarnAboutConflictBetweenQuoteBreakingAndSAB();
		}

		private void WarnAboutConflictBetweenQuoteBreakingAndSAB()
		{
			if (_includePhraseLevelLabels.Checked && _projectHasNestedQuotes && _model.PublishingInfo.BreakQuotesIntoBlocks &&
				_scrProjectSettings != null && !_scrProjectSettings.FirstLevelQuotesAreUnique)
			{
				var msg = string.Format(LocalizationManager.GetString("PublishDialog.PossibleIncompatibilityWithSAB",
					"This project has first-level quotes broken out into separate blocks, but it looks like the first-level" +
					" quotation marks may also be used for other levels (nested quotations). If you publish phrase-level labels," +
					" {2} will need to be configured to include the first-level quotation marks ({0} and {1})" +
					" as phrase-ending punctuation, but {2} might not be able to distinguish first-level quotes" +
					" (which should be considered as separate phrases) from other levels (which should not)." +
					" Are you sure you want to publish phrase-level labels?",
					"Param 0: first-level start quotation mark; " +
					"Param 1: first-level ending quotation mark; " +
					"Param 2: \"Scripture App Builder\" (product name)"),
					_scrProjectSettings.FirstLevelStartQuotationMark,
					_scrProjectSettings.FirstLevelEndQuotationMark,
					ScriptureAppBuilderPublishingMethod.kScriptureAppBuilder);
				if (DialogResult.No == MessageBox.Show(this, msg, ProductName, MessageBoxButtons.YesNo, MessageBoxIcon.Exclamation,
					MessageBoxDefaultButton.Button1))
					_includePhraseLevelLabels.Checked = false;
			}
		}

		protected override void OnResize(EventArgs e)
		{
			base.OnResize(e);

			_openFolderLink.MaximumSize = new Size(_publishButton.Location.X - _openFolderLink.Location.X - _publishButton.Margin.Left - _openFolderLink.Margin.Right,
				_openFolderLink.MaximumSize.Height);
			_destinationLabel.MaximumSize = _openFolderLink.MaximumSize;
		}

		private int minPauseNormalizationRow =>
			_tableLayoutPanelAudioNormalization.GetRow(_numericClipPauseMin);

		private int postHeadingPauseRow =>
			_tableLayoutPanelAudioNormalization.GetRow(_numericPostHeadingPauseMin);

		// Returns whether the pause tier that pauseControl (a Min or Max NumericUpDown)
		// belongs to has its "Apply" checkbox checked, i.e. whether its current value is
		// a deliberate, user-settled choice rather than just a cascaded-up default.
		private bool IsApplied(NumericUpDown pauseControl)
		{
			var row = _tableLayoutPanelAudioNormalization.GetCellPosition(pauseControl).Row;
			var checkBox = (CheckBox)_tableLayoutPanelAudioNormalization.GetControlFromPosition(0, row);
			return checkBox.Checked;
		}

		private void MinPauseValueChanged(object sender, EventArgs e)
		{
			var min = (NumericUpDown)sender;
			var cellMin = _tableLayoutPanelAudioNormalization.GetCellPosition(min);
			var max = (NumericUpDown)_tableLayoutPanelAudioNormalization
				.GetControlFromPosition(cellMin.Column + 2, cellMin.Row);
			if (min.Value > max.Value)
				max.Value = Math.Min(min.Value + max.Increment, max.Maximum);

			bool currentRowIsPostHeadingPause = cellMin.Row == postHeadingPauseRow;

			if (!currentRowIsPostHeadingPause &&
			    _tableLayoutPanelAudioNormalization.RowCount > cellMin.Row + 1 &&
			    cellMin.Row + 1 != postHeadingPauseRow)
			{
				var nextMin = (NumericUpDown)_tableLayoutPanelAudioNormalization
					.GetControlFromPosition(cellMin.Column, cellMin.Row + 1);

				if (min.Value > nextMin.Value)
					nextMin.Value = Math.Max(min.Value, nextMin.Minimum);
				else if (min.Value < nextMin.Value && !IsApplied(nextMin))
				{
					// Only ever pull nextMin DOWN, never up: if nextMin's own Designer
					// default happens to be higher than its current (already-cascaded)
					// value, that default is not a reason to raise it back up.
					var target = Math.Max(min.Value, _designerDefaultValue[nextMin]);
					if (target < nextMin.Value)
						nextMin.Value = target;
				}
			}
			if (!currentRowIsPostHeadingPause && cellMin.Row > minPauseNormalizationRow)
			{
				var prevMin = (NumericUpDown)_tableLayoutPanelAudioNormalization
					.GetControlFromPosition(cellMin.Column, cellMin.Row - 1);

				if (min.Value < prevMin.Value)
					prevMin.Value = Math.Max(min.Value, prevMin.Minimum);
			}

			EnforcePostHeadingPauseFloor(true);
		}

		private void MaxPauseValueChanged(object sender, EventArgs e)
		{
			var max = (NumericUpDown)sender;
			var cellMax = _tableLayoutPanelAudioNormalization.GetCellPosition(max);
			var min = (NumericUpDown)_tableLayoutPanelAudioNormalization
				.GetControlFromPosition(cellMax.Column - 2, cellMax.Row);

			bool currentRowIsPostHeadingPause = cellMax.Row == postHeadingPauseRow;
			if (currentRowIsPostHeadingPause && max.Value < _numericParagraphPauseMax.Value)
			{
				// An out-of-range post-heading maximum must be clamped to the paragraph-max
				// floor before it's used below to decide whether to lower the post-heading
				// minimum -- otherwise the pre-clamp (too-low) value can pull the minimum down
				// even though the clamped maximum ends up still above it.
				EnforcePostHeadingPauseFloor(false);
				return;
			}

			if (min.Value > max.Value)
				min.Value = Math.Max(max.Value - min.Increment, min.Minimum);

			if (!currentRowIsPostHeadingPause &&
			    _tableLayoutPanelAudioNormalization.RowCount > cellMax.Row + 1 &&
			    cellMax.Row + 1 != postHeadingPauseRow)
			{
				var nextMax = (NumericUpDown)_tableLayoutPanelAudioNormalization
					.GetControlFromPosition(cellMax.Column, cellMax.Row + 1);

				if (max.Value > nextMax.Value)
					nextMax.Value = Math.Min(max.Value, nextMax.Maximum);
				else if (max.Value < nextMax.Value && !IsApplied(nextMax))
				{
					// Only ever pull nextMax DOWN, never up: if nextMax's own Designer
					// default happens to be higher than its current (already-cascaded)
					// value, that default is not a reason to raise it back up.
					var target = Math.Max(max.Value, Math.Min(_designerDefaultValue[nextMax], nextMax.Maximum));
					if (target < nextMax.Value)
						nextMax.Value = target;
				}
			}
			if (!currentRowIsPostHeadingPause && cellMax.Row > minPauseNormalizationRow)
			{
				var prevMax = (NumericUpDown)_tableLayoutPanelAudioNormalization
					.GetControlFromPosition(cellMax.Column, cellMax.Row - 1);

				if (max.Value < prevMax.Value)
					prevMax.Value = Math.Max(max.Value, prevMax.Minimum);
			}

			EnforcePostHeadingPauseFloor(false);
		}

		// PostHeadingPause is orthogonal to the Clip/Paragraph/Section/Chapter scope chain (it's
		// the gap after a heading, not a broader-scope boundary) and is exempt from the cascade
		// above, but must never fall below ParagraphPause's current value -- which the chain
		// already keeps >= ClipPause, so this transitively floors against both.
		private void EnforcePostHeadingPauseFloor(bool isMin)
		{
			var postHeading = isMin ? _numericPostHeadingPauseMin : _numericPostHeadingPauseMax;
			var paragraph = isMin ? _numericParagraphPauseMin : _numericParagraphPauseMax;
			if (postHeading.Value < paragraph.Value)
				postHeading.Value = paragraph.Value;
		}

		private void _btnRestorePauseDefaults_Click(object sender, EventArgs e)
		{
			void SetWithoutCascading(NumericUpDown control, EventHandler handler, decimal value)
			{
				control.ValueChanged -= handler;
				control.Value = value;
				control.ValueChanged += handler;
			}

			SetWithoutCascading(_numericClipPauseMin, MinPauseValueChanged, (decimal)PauseData.Defaults.Clip.Min);
			SetWithoutCascading(_numericClipPauseMax, MaxPauseValueChanged, (decimal)PauseData.Defaults.Clip.Max);
			SetWithoutCascading(_numericParagraphPauseMin, MinPauseValueChanged, (decimal)PauseData.Defaults.Paragraph.Min);
			SetWithoutCascading(_numericParagraphPauseMax, MaxPauseValueChanged, (decimal)PauseData.Defaults.Paragraph.Max);
			SetWithoutCascading(_numericSectionPauseMin, MinPauseValueChanged, (decimal)PauseData.Defaults.Section.Min);
			SetWithoutCascading(_numericSectionPauseMax, MaxPauseValueChanged, (decimal)PauseData.Defaults.Section.Max);
			SetWithoutCascading(_numericChapterPauseMin, MinPauseValueChanged, (decimal)PauseData.Defaults.Chapter.Min);
			SetWithoutCascading(_numericChapterPauseMax, MaxPauseValueChanged, (decimal)PauseData.Defaults.Chapter.Max);
			SetWithoutCascading(_numericPostHeadingPauseMin, MinPauseValueChanged, (decimal)PauseData.Defaults.PostHeading.Min);
			SetWithoutCascading(_numericPostHeadingPauseMax, MaxPauseValueChanged, (decimal)PauseData.Defaults.PostHeading.Max);
		}
	}
}
