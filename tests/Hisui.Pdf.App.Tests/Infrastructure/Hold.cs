using System.Reflection;

namespace Hisui.Pdf.App.Tests.Infrastructure;

/// <summary>
/// A real service whose first call (or n-th) of one method is computed at once (on the arguments given, e.g. the source
/// as it was read) but completes only when the test releases it, so another edit can commit meanwhile. Every other call
/// goes straight to the real service.
/// </summary>
public class Hold<T> : DispatchProxy where T : class
{
    private T _inner = null!;
    private string _method = "";
    private int _calls;
    private int _call = 1;
    private bool _settled;
    private bool _deferred;

    /// <summary>Set when the held call was made.</summary>
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completed by the test: the held call returns its result.</summary>
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="settled"><see cref="Started"/> is set only once the real call has completed (a call that
    /// reads its arguments on another thread, as a build of the session does, has read them by then).</param>
    /// <param name="deferred">The real call is made only once the test releases it (it reads its arguments as
    /// they are then: a session changed meanwhile).</param>
    public static (T Service, Hold<T> Hold) Over(T inner, string method, int call = 1, bool settled = false, bool deferred = false)
    {
        var proxy = Create<T, Hold<T>>();
        var hold = (Hold<T>)(object)proxy;
        hold._inner = inner;
        hold._method = method;
        hold._call = call;
        hold._settled = settled;
        hold._deferred = deferred;
        return (proxy, hold);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var held = targetMethod!.Name == _method && targetMethod.ReturnType.IsGenericType &&
                   typeof(Task).IsAssignableFrom(targetMethod.ReturnType) && Interlocked.Increment(ref _calls) == _call;
        if (held && _deferred)
            return typeof(Hold<T>).GetMethod(nameof(DeferAsync), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(targetMethod.ReturnType.GetGenericArguments()[0]).Invoke(this, [targetMethod, args]);
        object? result;
        try { result = targetMethod.Invoke(_inner, args); }
        catch (TargetInvocationException e) when (e.InnerException is not null) { throw e.InnerException; }
        if (!held || result is not Task)
            return result;
        return typeof(Hold<T>).GetMethod(nameof(DelayAsync), BindingFlags.NonPublic | BindingFlags.Instance)!
            .MakeGenericMethod(targetMethod.ReturnType.GetGenericArguments()[0]).Invoke(this, [result]);
    }

    private async Task<TResult> DeferAsync<TResult>(MethodInfo method, object?[]? args)
    {
        Started.TrySetResult();
        await Release.Task;
        try { return await (Task<TResult>)method.Invoke(_inner, args)!; }
        catch (TargetInvocationException e) when (e.InnerException is not null) { throw e.InnerException; }
    }

    private async Task<TResult> DelayAsync<TResult>(Task<TResult> inner)
    {
        if (_settled) await ((Task)inner).ContinueWith(_ => { }, TaskScheduler.Default);
        Started.TrySetResult();
        await Release.Task;
        return await inner;
    }
}
