using System;
using System.Windows.Forms;

namespace ScreenOCRTranslator.DetectionTraining;

internal sealed partial class TrainingWindow
{
    private readonly CheckBox freezeBn = new() { Text = "V3 固定 BN 統計", Checked = true, AutoSize = true };
    private bool manualTrainingActive, trainingStopRequested, closeAfterSave;
    private Action afterSave;

    internal bool ManualTrainingActive => manualTrainingActive;

    internal bool CloseTrainingAfterSave(Action whenSaved)
    {
        if (trainingRun == null) return false;
        TryLocal(() =>
        {
            StopTraining();
            closeAfterSave = true;
            afterSave = whenSaved ?? afterSave;
        });
        return true;
    }

    private void CompleteDeferredClose()
    {
        if (!closeAfterSave || IsDisposed || Disposing) return;
        closeAfterSave = false;
        Action callback = afterSave;
        afterSave = null;
        BeginInvoke(new Action(() =>
        {
            if (callback != null) callback();
            else if (!IsDisposed) Close();
        }));
    }
}
