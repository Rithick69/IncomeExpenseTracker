using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using IncomeExpenditureTracker.Models;
using IncomeExpenditureTracker.Services.Messaging;
using IncomeExpenditureTracker.Services.Orchestration;
using IncomeExpenditureTracker.UI.Shared;

namespace IncomeExpenditureTracker.UI.MasterData
{
    public partial class UserSettingFormViewModel : FormViewModelBase
    {
        private readonly int? _settingKeyHash;
        private readonly string? _explicitSettingKey;

        [ObservableProperty] private string _settingKey = string.Empty;

        private string _settingValue = string.Empty;
        public string SettingValue
        {
            get => _settingValue;
            set
            {
                if (SetProperty(ref _settingValue, value))
                {
                    var check = InputValidator.ValidateText(value, "Setting Value", isRequired: true, minLength: 1, maxLength: 200, allowNewlines: false);
                    if (!check.IsValid) AddError(nameof(SettingValue), check.ErrorMessage!);
                    else ClearError(nameof(SettingValue));

                    SaveCommand.NotifyCanExecuteChanged();
                }
            }
        }

        /// <summary>
        /// Existing constructor retained for compatibility with ShowEntityFormModalMessage(int? id).
        /// </summary>
        public UserSettingFormViewModel(IMasterDataOrchestrator orchestrator, IApplicationBroker broker, int? settingKeyHash = null)
            : base(orchestrator, broker, null)
        {
            _settingKeyHash = settingKeyHash;
        }

        /// <summary>
        /// Direct key-based constructor (avoids GetHashCode lookup when modal routing passes SettingKey directly).
        /// </summary>
        public UserSettingFormViewModel(IMasterDataOrchestrator orchestrator, IApplicationBroker broker, string settingKey)
            : base(orchestrator, broker, null)
        {
            _explicitSettingKey = settingKey;
        }

        [RelayCommand]
        public Task InitializeAsync() => RunInitializeAsync(async ct =>
        {
            try
            {
                UserSetting? existing = null;

                if (!string.IsNullOrWhiteSpace(_explicitSettingKey))
                {
                    var value = await Orchestrator.GetUserSettingsAsync(_explicitSettingKey, ViewToken);
                    existing = new UserSetting { SettingKey = _explicitSettingKey, SettingValue = value ?? string.Empty };
                }
                else if (_settingKeyHash.HasValue)
                {
                    var allSettings = await Orchestrator.GetAllSettingsAsync(ViewToken);
                    existing = allSettings.FirstOrDefault(c =>
                        c.SettingKey != null &&
                        c.SettingKey.GetHashCode() == _settingKeyHash.Value);
                }

                if (existing != null)
                {
                    RunOnUIThread(() =>
                    {
                        SettingKey = existing.SettingKey;
                        _settingValue = existing.SettingValue ?? string.Empty;
                        OnPropertyChanged(nameof(SettingValue));
                        SaveCommand.NotifyCanExecuteChanged();
                    });
                }
            }
            catch (OperationCanceledException) { /* Modal closed during init */ }
        }, "UserSetting");

        protected override bool CanSave() =>
            !string.IsNullOrWhiteSpace(SettingKey) &&
            !string.IsNullOrWhiteSpace(SettingValue);

        protected override async Task ExecuteSaveAsync(CancellationToken ct)
        {
            // MasterDataOrchestrator.SetUserSettingAsync already broadcasts EntityUpdatedMessage.
            await Orchestrator.SetUserSettingAsync(SettingKey, SettingValue.Trim(), ct);
        }
    }
}