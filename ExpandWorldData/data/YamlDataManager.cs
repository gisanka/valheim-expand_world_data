using System.Collections.Generic;
using System.IO;
using Common;
using Service;

namespace ExpandWorldData.Data;

public enum SetResult
{
  Applied,
  /// <summary>Previous state is kept (parse error, nothing usable).</summary>
  Failed,
  /// <summary>Files were rewritten on disk, so they must be read again.</summary>
  Rewritten
}

/// <summary>Create/read lifecycle shared by YAML-backed data managers. Missing files are always created, applied only when enabled.</summary>
public abstract class YamlDataManager
{
  protected abstract string FilePath { get; }
  protected abstract string Pattern { get; }
  protected abstract bool DataEnabled { get; }
  protected static SetResult Result(bool applied) => applied ? SetResult.Applied : SetResult.Failed;
  /// <summary>Applies the files. Empty means default data. Must not change the state unless Applied is returned. Exceptions are logged and count as Failed.</summary>
  protected abstract SetResult Set(Dictionary<string, string> files);
  /// <summary>Writes the default config file content. May no-op if there's nothing to write.</summary>
  protected abstract void WriteDefaultConfig();
  /// <summary>Migrations rewrite files, so only the server with the setting enabled may run them.</summary>
  public static bool MigrationEnabled => Configuration.DataMigration && Helper.IsServer();
  public static bool BackfillEnabled => MigrationEnabled && AllowBackfill;
  private static bool AllowBackfill = true;
  /// <summary>Runs after files were applied (or defaults restored when disabled).</summary>
  protected virtual void OnApplied(Dictionary<string, string> files) { }
  // Disabled data must not touch anything unless custom data was previously applied.
  private bool Customized;

  public void CreateConfigs()
  {
    if (Helper.IsClient() || File.Exists(FilePath)) return;
    EwdReloadTrace.Write($"write=default-config path={EwdReloadTrace.Quote(FilePath)} pattern={Pattern}");
    WriteDefaultConfig();
    Yaml.IgnoreWrites(Pattern);
  }

  public void ReadConfigs()
  {
    using var trace = EwdReloadTrace.Begin("EWD.YamlDataManager.ReadConfigs", $"pattern={Pattern}");
    if (Helper.IsClient()) { trace.Complete("skip-client"); return; }
    // Written even when disabled so users have a file to start from.
    CreateConfigs();
    if (!DataEnabled)
    {
      var disabledResult = Apply([]);
      if (disabledResult == SetResult.Applied) OnApplied([]);
      trace.Complete($"disabled-{disabledResult}");
      return;
    }
    // Rewrites are read right away so the watcher doesn't cause a second load.
    var files = DataManager.Read(Pattern);
    if (files == null) { trace.Complete("read-failed"); return; }
    var result = Apply(files);
    trace.Mark($"apply result={result}");
    if (result == SetResult.Rewritten)
    {
      Yaml.IgnoreWrites(Pattern);
      files = DataManager.Read(Pattern);
      if (files == null) { trace.Complete("read-failed"); return; }
      var previousBackfill = AllowBackfill;
      AllowBackfill = false;
      try
      {
        result = Apply(files);
        trace.Mark($"reapply-rewritten result={result}");
      }
      finally
      {
        AllowBackfill = previousBackfill;
      }
    }
    if (result == SetResult.Applied) OnApplied(files);
    else if (result == SetResult.Rewritten)
      Log.Warning($"{Pattern}: Files were rewritten again while loading. Skipped.");
    trace.Complete(result.ToString());
  }

  protected SetResult Apply(Dictionary<string, string> files)
  {
    using var trace = EwdReloadTrace.Begin("EWD.YamlDataManager.Apply", $"pattern={Pattern} files={files.Count} customized={Customized}");
    if (files.Count == 0 && !Customized) { trace.Complete("skip-no-custom-data"); return SetResult.Applied; }
    SetResult result;
    try
    {
      result = Set(files);
    }
    catch (System.Exception e)
    {
      Log.Error(e.Message);
      Log.Error(e.StackTrace);
      trace.Complete("exception");
      return SetResult.Failed;
    }
    trace.Mark($"set result={result}");
    if (result != SetResult.Applied) { trace.Complete(result.ToString()); return result; }
    Customized = files.Count > 0;
    Refresh.Request(Regen.Patches);
    trace.Complete(result.ToString());
    return result;
  }
}
