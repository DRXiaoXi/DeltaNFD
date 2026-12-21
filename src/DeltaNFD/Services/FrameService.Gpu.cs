namespace DeltaNFD.Services;

public sealed partial class FrameService
{
    private bool _gameGpuPriorityEnabled;
    private FrameGpuPriority _gameGpuPriority = FrameGpuPriority.High;
    public bool GameGpuPriorityEnabled
    {
        get => _gameGpuPriorityEnabled || _gamePriorityEnabled;
        set
        {
            if (!FeaturesEditable || (_gamePriorityEnabled == value && _gameGpuPriorityEnabled == value)) return;
            _gamePriorityEnabled = value;
            _gameGpuPriorityEnabled = value;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(GameProcessPriorityEnabled));
            OnPropertyChanged(nameof(GamePriorityStatusText));
            OnPropertyChanged(nameof(GameGpuPriorityStatusText));
        }
    }
    public FrameGpuPriority GameGpuPriority
    {
        get => _gameGpuPriority;
        set { if (!FeaturesEditable || !Enum.IsDefined(value) || value == _gameGpuPriority) return; _gameGpuPriority = value; SaveSettings(); OnPropertyChanged(); }
    }
    public string GameGpuPriorityStatusText => GamePriorityStatusText;
    private void NotifyGpuPresentation()
    {
        OnPropertyChanged(nameof(GamePriorityStatusText));
        OnPropertyChanged(nameof(GameGpuPriorityStatusText));
    }
}
