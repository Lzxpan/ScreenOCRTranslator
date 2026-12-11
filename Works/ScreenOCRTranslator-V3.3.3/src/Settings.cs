namespace ScreenOCRTranslator.Properties {
    
    
    // 這個類別可以讓您處理設定類別上的特定事件:
    //  在設定值變更之前引發 SettingChanging 事件。
    //  在設定值變更之後引發 PropertyChanged 事件。
    //  在載入設定值之後引發 SettingsLoaded 事件。
    //  在儲存設定值之前引發 SettingsSaving 事件。
    internal sealed partial class Settings {
        
        public Settings() {
            // // 若要加入用於儲存與變更設定的事件處理常式，請取消註解下列程式行:
            //
            // this.SettingChanging += this.SettingChangingEventHandler;
            //
            // this.SettingsSaving += this.SettingsSavingEventHandler;
            //
        }
        
        private bool legacyIndicesChecked;

        // 2026-11-08 Steve Peng：存檔器保留已移除的舊索引；成功保存後，只從目前 EXE 的使用者設定清除這兩鍵。
        public override void Save()
        {
            base.Save();
            if (legacyIndicesChecked) return;

            const string sectionName = "userSettings/ScreenOCRTranslator.Properties.Settings";
            try
            {
                var file = System.Configuration.ConfigurationManager.OpenExeConfiguration(
                    System.Configuration.ConfigurationUserLevel.PerUserRoamingAndLocal);
                if (file.GetSection(sectionName) is System.Configuration.ClientSettingsSection section)
                {
                    var oldMode = section.Settings.Get("TranslationModeIndex");
                    var oldLanguage = section.Settings.Get("LanguageModeIndex");
                    if (oldMode != null || oldLanguage != null)
                    {
                        if (oldMode != null) section.Settings.Remove(oldMode);
                        if (oldLanguage != null) section.Settings.Remove(oldLanguage);
                        file.Save(System.Configuration.ConfigurationSaveMode.Modified);
                        System.Configuration.ConfigurationManager.RefreshSection(sectionName);
                    }
                }
                legacyIndicesChecked = true;
            }
            catch (System.Exception ex) when (ex is System.Configuration.ConfigurationErrorsException or
                System.IO.IOException or System.UnauthorizedAccessException)
            {
                DiagnosticLog.Write("settings.legacy_cleanup_deferred", new { exception_type = ex.GetType().Name });
            }
        }

        private void SettingChangingEventHandler(object sender, System.Configuration.SettingChangingEventArgs e) {
            // 在此加入程式碼以處理 SettingChangingEvent 事件。
        }
        
        private void SettingsSavingEventHandler(object sender, System.ComponentModel.CancelEventArgs e) {
            // 在此加入程式碼以處理 SettingsSaving 事件。
        }
    }
}
