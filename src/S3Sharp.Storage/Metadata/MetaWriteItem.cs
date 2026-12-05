namespace S3Sharp.Storage.Metadata;

/// <summary>A queued write plus the task that reports its committed outcome.</summary>
internal sealed class MetaWriteItem
{
    private readonly TaskCompletionSource _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private State _state;
    private Exception? _error;

    public MetaWriteItem(MetaWriteAction action, CancellationToken cancellationToken)
    {
        Action = action;
        CancellationToken = cancellationToken;
    }

    private enum State
    {
        Pending,
        Succeeded,
        Failed,
        Canceled,
    }

    public MetaWriteAction Action { get; }

    public CancellationToken CancellationToken { get; }

    public Task Completion => _completion.Task;

    public void MarkSucceeded() => _state = State.Succeeded;

    public void MarkCanceled() => _state = State.Canceled;

    public void MarkFailed(Exception exception)
    {
        if (_state != State.Canceled)
        {
            _state = State.Failed;
            _error = exception;
        }
    }

    /// <summary>Fails the item when the surrounding transaction could not be committed.</summary>
    public void MarkBatchFailed(Exception exception)
    {
        if (_state is State.Pending or State.Succeeded)
        {
            _state = State.Failed;
            _error = exception;
        }
    }

    /// <summary>Publishes the outcome. Must only be called after the batch transaction is resolved.</summary>
    public void Complete()
    {
        switch (_state)
        {
            case State.Succeeded:
                _completion.TrySetResult();
                break;
            case State.Canceled:
                _completion.TrySetCanceled(CancellationToken);
                break;
            case State.Failed:
                _completion.TrySetException(_error!);
                break;
            default:
                _completion.TrySetException(
                    new InvalidOperationException("The write item finished without an outcome."));
                break;
        }
    }
}
