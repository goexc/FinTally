namespace FinTally.App.Services;

public interface IApplicationLifecycleService
{
    void RequestRestart();
}

public sealed class ApplicationLifecycleService : IApplicationLifecycleService
{
    private readonly Action _restartAction;

    public ApplicationLifecycleService(Action restartAction)
    {
        _restartAction = restartAction;
    }

    public void RequestRestart() => _restartAction();
}
