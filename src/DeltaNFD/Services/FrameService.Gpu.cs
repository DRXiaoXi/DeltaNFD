namespace DeltaNFD.Services;

public sealed partial class FrameService
{
    private bool _gameGpuPriorityEnabled;
    private FrameGpuPriority _gameGpuPriority = FrameGpuPriority.High;
    public FrameGpuPriority GameGpuPriority
    {
        get => _gameGpuPriority;
        set { if (!FeaturesEditable || !Enum.IsDefined(value) || value == _gameGpuPriority) return; _gameGpuPriority = value; SaveSettings(); OnPropertyChanged(); }
    }
    private void NotifyGpuPresentation() => OnPropertyChanged(nameof(GamePriorityStatusText));
}
