using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Service;

// Debug-only tracing at the existing FileSystemWatcher dispatch boundary.
internal sealed class EwdReloadTrace : ISynchronizeInvoke
{
  private readonly ISynchronizeInvoke Target;
  private readonly int WatcherId;
  private readonly string Consumer;
  private static int NextWatcher;
  private static long NextId;
  private static int PendingCallbacks;
  [ThreadStatic] private static FileSystemEventArgs? ActiveEvent;
  [ThreadStatic] private static long EventId;
  [ThreadStatic] private static long OperationId;

  private EwdReloadTrace(FileSystemWatcher watcher, ISynchronizeInvoke target, string consumer)
  {
    Target = target;
    Consumer = consumer;
    WatcherId = Interlocked.Increment(ref NextWatcher);
    Write($"watcher={WatcherId} register consumer={Consumer} root={Quote(watcher.Path)} filter={Quote(watcher.Filter)} recursive={watcher.IncludeSubdirectories} notify={watcher.NotifyFilter} buffer={watcher.InternalBufferSize} frequency={Stopwatch.Frequency} build={typeof(EwdReloadTrace).Module.ModuleVersionId} synchronizer={target.GetType().FullName} synchronizerBuild={target.GetType().Module.ModuleVersionId}");
    watcher.Error += (_, e) => Write($"watcher={WatcherId} watcher-error consumer={Consumer} error={Quote(e.GetException().ToString())}");
  }

  public static ISynchronizeInvoke? Wrap(FileSystemWatcher watcher, ISynchronizeInvoke? target, string consumer)
  {
    if (target != null) return new EwdReloadTrace(watcher, target, consumer);
    Write($"watcher-untraced reason=no-synchronizer consumer={consumer} root={Quote(watcher.Path)}");
    return null;
  }

  public static string Describe(Delegate action) =>
    $"{action.Method.DeclaringType?.Assembly.GetName().Name}:{action.Method.DeclaringType?.FullName}.{action.Method.Name}";

  public static string Quote(string value) =>
    "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n") + "\"";

  private static string Ms(long ticks) =>
    (ticks * 1000d / Stopwatch.Frequency).ToString("F3", CultureInfo.InvariantCulture);

  public static void Write(string message)
  {
    // Diagnostic logging must not break a load or watcher callback.
    try
    {
      Log.Info($"[ReloadTrace EWD] utc={DateTime.UtcNow:O} tick={Stopwatch.GetTimestamp()} thread={Thread.CurrentThread.ManagedThreadId} event={EventId} op={OperationId} {message}");
    }
    catch (Exception) { }
  }

  public bool InvokeRequired => Target.InvokeRequired;

  private sealed class Request(long id, long tick, FileSystemEventArgs? file, bool queued)
  {
    internal readonly long Id = id, Tick = tick;
    internal readonly FileSystemEventArgs? File = file;
    internal int Pending = queued ? 1 : 0;
  }

  public IAsyncResult BeginInvoke(Delegate method, object?[]? args)
  {
    var request = Capture(args, "begin-invoke");
    try
    {
      return Target.BeginInvoke(new Func<object?>(() => Dispatch(() => method.DynamicInvoke(args), request)), Array.Empty<object>());
    }
    catch (Exception ex)
    {
      Dequeue(request);
      Write($"watcher={WatcherId} request={request.Id} dispatch-failed error={Quote(ex.ToString())}");
      throw;
    }
  }

  public object? EndInvoke(IAsyncResult result) => Target.EndInvoke(result);

  public object? Invoke(Delegate method, object?[]? args)
  {
    var request = Capture(args, "invoke");
    try { return Target.Invoke(new Func<object?>(() => Dispatch(() => method.DynamicInvoke(args), request)), Array.Empty<object>()); }
    finally { Dequeue(request); }
  }

  // Some watcher implementations invoke handlers directly when no marshal is required.
  public static void RunEvent(object? sender, FileSystemEventArgs file, Action action)
  {
    if (ReferenceEquals(ActiveEvent, file) || sender is not FileSystemWatcher watcher ||
        watcher.SynchronizingObject is not EwdReloadTrace trace)
    {
      action();
      return;
    }
    var request = trace.Capture(new object?[] { sender, file }, "direct");
    trace.Dispatch(() => { action(); return null; }, request);
  }

  private Request Capture(object?[]? args, string delivery)
  {
    var tick = Stopwatch.GetTimestamp();
    var id = Interlocked.Increment(ref NextId);
    var file = args != null && args.Length > 1 ? args[1] as FileSystemEventArgs : null;
    var queued = delivery != "direct";
    if (queued) Interlocked.Increment(ref PendingCallbacks);
    var detail = file == null ? "kind=other" : $"kind={file.ChangeType} path={Quote(file.FullPath)}";
    if (file is RenamedEventArgs renamed) detail += $" old={Quote(renamed.OldFullPath)}";
    Write($"watcher={WatcherId} request={id} arrival consumer={Consumer} delivery={delivery} pending={Volatile.Read(ref PendingCallbacks)} arrivalTick={tick} {detail}");
    return new Request(id, tick, file, queued);
  }

  private static void Dequeue(Request request)
  {
    if (Interlocked.Exchange(ref request.Pending, 0) != 0) Interlocked.Decrement(ref PendingCallbacks);
  }

  private static string Snapshot(FileSystemEventArgs? file)
  {
    if (file == null) return "";
    try
    {
      var info = new FileInfo(file.FullPath);
      return info.Exists ? $" dispatchPath={Quote(file.FullPath)} dispatchSize={info.Length} dispatchMtimeUtc={info.LastWriteTimeUtc:O}" :
        $" dispatchPath={Quote(file.FullPath)} dispatchFileExists=false";
    }
    catch (Exception ex) { return $" dispatchMetadataError={ex.GetType().Name}"; }
  }

  public static bool IsTrigger(string path)
  {
    if (ActiveEvent == null) return false;
    try
    {
      var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
      return string.Equals(Path.GetFullPath(path), Path.GetFullPath(ActiveEvent.FullPath), comparison);
    }
    catch (Exception) { return false; }
  }

  private object? Dispatch(Func<object?> action, Request request)
  {
    Dequeue(request);
    var previous = EventId;
    var previousFile = ActiveEvent;
    EventId = request.Id;
    ActiveEvent = request.File;
    var start = Stopwatch.GetTimestamp();
    Write($"watcher={WatcherId} callback-begin consumer={Consumer} pending={Volatile.Read(ref PendingCallbacks)} queueMs={Ms(start - request.Tick)}{Snapshot(request.File)}");
    var outcome = "returned";
    try { return action(); }
    catch (Exception ex)
    {
      outcome = "exception";
      Write($"callback-error error={Quote(ex.ToString())}");
      throw;
    }
    finally
    {
      Write($"watcher={WatcherId} callback-end consumer={Consumer} outcome={outcome} elapsedMs={Ms(Stopwatch.GetTimestamp() - start)}");
      ActiveEvent = previousFile;
      EventId = previous;
    }
  }

  public static Scope Begin(string operation, string detail = "") => new(operation, detail);

  public sealed class Scope : IDisposable
  {
    private readonly string Name;
    private readonly long Id, Parent, Start;
    private long Last;
    private readonly int Gc0, Gc1, Gc2;
    private readonly long Heap;
    private readonly List<string> Records = new();
    private string Outcome = "not-completed";
    private int Count;

    internal Scope(string name, string detail)
    {
      Name = name;
      Parent = OperationId;
      Id = Interlocked.Increment(ref NextId);
      OperationId = Id;
      Start = Last = Stopwatch.GetTimestamp();
      Gc0 = GC.CollectionCount(0);
      Gc1 = GC.CollectionCount(1);
      Gc2 = GC.CollectionCount(2);
      Heap = GC.GetTotalMemory(false);
      Write($"begin name={Name} parent={Parent} {detail}");
      if (EventId == 0 && Parent == 0)
        Write($"direct-caller stack={Quote(Environment.StackTrace)}");
    }

    public void Mark(string phase)
    {
      var now = Stopwatch.GetTimestamp();
      Write($"phase name={Name} phase={phase} deltaMs={Ms(now - Last)} totalMs={Ms(now - Start)}");
      Last = now;
    }

    public void Files(IEnumerable<string> paths)
    {
      foreach (var path in paths) Add($"planned={Quote(path)}");
      Flush();
    }

    public void File(string path, long start, bool completed, string detail = "")
    {
      Add($"path={Quote(path)} startTick={start} elapsedMs={Ms(Stopwatch.GetTimestamp() - start)} returned={completed} {detail}");
    }

    private void Add(string record)
    {
      Records.Add(record);
      Count++;
      if (Records.Count >= 12) Flush();
    }

    private void Flush()
    {
      if (Records.Count == 0) return;
      Write($"files name={Name} records={string.Join(" | ", Records)}");
      Records.Clear();
    }

    public void Complete(string outcome = "completed") => Outcome = outcome;

    public void Dispose()
    {
      Flush();
      Write($"end name={Name} outcome={Outcome} elapsedMs={Ms(Stopwatch.GetTimestamp() - Start)} fileRecords={Count} gc={GC.CollectionCount(0) - Gc0}/{GC.CollectionCount(1) - Gc1}/{GC.CollectionCount(2) - Gc2} heapDelta={GC.GetTotalMemory(false) - Heap}");
      OperationId = Parent;
    }
  }
}
