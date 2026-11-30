using DeltaNFD.Services.Backends;

namespace DeltaNFD.ViewModels;

public partial class DashboardViewModel
{
    private PlayerDeskHealthText _desk = PlayerDeskHealthPresentation.Create(new(null, false, false,
        PlayerDeskCheckStep.None, null, DashboardHealthState.Information, DashboardHealthState.Information, false));

    public string DeskHeadline => _desk.Headline;
    public string DeskDescription => _desk.Description;
    public string DeskGameState => _desk.GameState;
    public string DeskCheckStamp => _desk.CheckStamp;
    public string DeskShaderBadge => _desk.ShaderBadge;
    public string DeskAceBadge => _desk.AceBadge;

    partial void UpdateDeskPresentation()
    {
        var sameTarget = HealthTargetMatches;
        var game = _healthStateObserved ? PageBackendSessions.Manager.DeltaRunning : null;
        if (game == false && _observedPauseEpoch != Volatile.Read(ref _healthPauseEpoch)) game = null;
        // A paused refresh may already have filled one row. Only the prior committed round belongs under “上次”.
        var retained = game != false ? _healthBefore : null;
        var shader = retained?.Shader ?? ShaderHealthState;
        var ace = retained?.Ace ?? AceHealthState;
        var runtime = retained?.Runtime ?? RuntimeHealthState;
        var next = PlayerDeskHealthPresentation.Create(new(game, _healthCustomTarget, HealthDirectoryReady,
            sameTarget ? _healthStep : PlayerDeskCheckStep.None, sameTarget ? _healthCheckedAt : null,
            shader, ace, sameTarget && RuntimeUiEnabled && runtime == DashboardHealthState.Warning, RuntimeUiEnabled));
        var previous = _desk;
        if (next == previous) return;
        _desk = next; // All six getters see the same input, including from inside a binding callback.
        if (next.Headline != previous.Headline) OnPropertyChanged(nameof(DeskHeadline));
        if (next.Description != previous.Description) OnPropertyChanged(nameof(DeskDescription));
        if (next.GameState != previous.GameState) OnPropertyChanged(nameof(DeskGameState));
        if (next.CheckStamp != previous.CheckStamp) OnPropertyChanged(nameof(DeskCheckStamp));
        if (next.ShaderBadge != previous.ShaderBadge) OnPropertyChanged(nameof(DeskShaderBadge));
        if (next.AceBadge != previous.AceBadge) OnPropertyChanged(nameof(DeskAceBadge));
    }
}
