using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using BepInEx.Configuration;
using Common;
using ExpandWorldData.Locations;
using HarmonyLib;
using NUnit.Framework;
using Service;

namespace ExpandWorldData.Tests;

[TestFixture, NonParallelizable]
public class ServerOnlyReviewTests
{
  private const BindingFlags Static = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
  private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
  private readonly Dictionary<FieldInfo, object?> previous = [];
  private object? mode;
  private ConfigFile config = null!;
  private string directory = null!;
  private Harmony? harmony;

  [SetUp]
  public void SetUp()
  {
    previous.Clear();
    harmony = null;
    mode = typeof(Configuration).GetProperty(nameof(Configuration.ServerOnly))!.GetValue(null);
    foreach (var name in new[] { "LocalServerOnly", "configServerOnly", "configDataReload", "configDataWorld" })
      Save(typeof(Configuration).GetField(name, Static)!);
    foreach (var name in new[] { "Pending", "Timer" }) Save(typeof(Refresh).GetField(name, Static)!);
    directory = Path.Combine(Path.GetTempPath(), nameof(ServerOnlyReviewTests), Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    config = new ConfigFile(Path.Combine(directory, "test.cfg"), false) { SaveOnConfigSet = false };
  }

  private void Save(FieldInfo field) => previous.Add(field, field.GetValue(null));
  private static void SetMode(bool value) => typeof(Configuration).GetProperty(nameof(Configuration.ServerOnly))!.SetValue(null, value);
  private static void Apply(ConfigEntryBase entry, bool restore) => typeof(Configuration).GetMethod("ApplyServerOnly", Static)!
    .Invoke(null, new object[] { entry, restore });

  [TearDown]
  public void TearDown()
  {
    harmony?.UnpatchSelf();
    foreach (var pair in previous) pair.Key.SetValue(null, pair.Value);
    typeof(Configuration).GetProperty(nameof(Configuration.ServerOnly))!.SetValue(null, mode);
    Directory.Delete(directory, true);
  }

  [TestCase(false, false)]
  [TestCase(false, true)]
  [TestCase(true, false)]
  [TestCase(true, true)]
  public void LogoutRestoresStartupModeRatherThanPendingSavedChoice(bool startup, bool remote)
  {
    typeof(Configuration).GetField("LocalServerOnly", Static)!.SetValue(null, startup);
    SetMode(startup);
    var entry = config.Bind("Test", "Server only", startup);
    Configuration.configServerOnly = entry;
    entry.Value = !startup;
    Assert.That(Configuration.ServerOnly, Is.EqualTo(startup));
    var pending = entry.Value;
    entry.Value = remote;
    Apply(entry, false);
    Assert.That(Configuration.ServerOnly, Is.EqualTo(remote));
    entry.Value = pending;
    Apply(entry, true);
    Assert.That(Configuration.ServerOnly, Is.EqualTo(startup), "Subsequent local hosting must keep the startup mode.");
    Assert.That(entry.Value, Is.EqualTo(pending), "The choice for the next restart must be preserved.");
  }

  [TestCase(false)]
  [TestCase(true)]
  public void AdminUpdatesSendDesiredValueWhileServerPacketsSendActiveValue(bool active)
  {
    var entry = config.Bind("Test", "Server only", active);
    Configuration.configServerOnly = entry;
    SetMode(active);
    entry.Value = !active;
    var policy = typeof(Configuration).GetMethod("GetSyncedValue", Static)!;
    Assert.That(policy.Invoke(null, new object[] { entry, false, false }), Is.EqualTo(!active));
    Assert.That(policy.Invoke(null, new object[] { entry, false, true }), Is.EqualTo(active));
    Assert.That(policy.Invoke(null, new object[] { entry, true, true }), Is.EqualTo(active));
    var writer = typeof(ServerSync.ConfigSync).GetMethod("ConfigsToPackage", Static)!;
    Assert.That(PatchProcessor.GetOriginalInstructions(writer).Count(code => code.Calls(policy)), Is.EqualTo(1));
  }

  [Test]
  public void FullPacketsAreParsedBeforeExistingStateIsReset()
  {
    var receive = typeof(ServerSync.ConfigSync).GetMethod("HandleConfigSyncRPC", Instance)!;
    var instructions = PatchProcessor.GetOriginalInstructions(receive);
    var parse = instructions.FindIndex(code => code.operand is MethodInfo method && method.Name == "ReadConfigsFromPackage");
    var reset = instructions.FindIndex(code => code.operand is MethodInfo method && method.Name == "resetConfigsFromServer");
    Assert.That(parse, Is.GreaterThan(0));
    Assert.That(reset, Is.GreaterThan(parse));
  }

  [TestCase(DataMode.On)]
  [TestCase(DataMode.Off)]
  [TestCase(DataMode.Automatic)]
  public void DeletedIgnoredFileIsRecreatedWithoutChangingSavedDataMode(DataMode saved)
  {
    SetMode(true);
    var entry = config.Bind("Test", "World data", saved);
    Configuration.configDataWorld = entry;
    Configuration.configDataReload = config.Bind("Test", "Reload", true);
    var path = Path.Combine(directory, "expand_world.yaml");
    var closure = typeof(Yaml).GetNestedTypes(Static).Single(type =>
      type.GetFields(Instance).Any(field => field.FieldType == typeof(ConfigEntry<DataMode>))
      && type.GetFields(Instance).Any(field => field.FieldType == typeof(Action)));
    var callback = closure.GetMethods(Instance).Single(method => method.Name.Contains("Changed") && method.GetParameters().Length == 1);
    var state = Activator.CreateInstance(closure, true)!;
    var calls = 0;
    foreach (var field in closure.GetFields(Instance))
    {
      if (field.FieldType == typeof(ConfigEntry<DataMode>)) field.SetValue(state, entry);
      if (field.FieldType == typeof(Action)) field.SetValue(state, (Action)(() => { calls++; File.WriteAllText(path, "defaults"); }));
    }
    callback.Invoke(state, new object[] { path });
    Assert.That(calls, Is.EqualTo(1));
    Assert.That(File.ReadAllText(path), Is.EqualTo("defaults"));
    callback.Invoke(state, new object[] { path });
    Assert.That(calls, Is.EqualTo(1), "An existing ignored file must not enable or reload custom data.");
    Assert.That(entry.Value, Is.EqualTo(saved));
    Assert.That(Configuration.DataWorld, Is.False);
  }

  [TestCase(true)]
  [TestCase(false)]
  public void LocationTableReloadPreservesNativeNoBuildOnlyInServerOnly(bool serverOnly)
  {
    SetMode(serverOnly);
    var manager = typeof(LocationClientData);
    var set = manager.GetMethod("SetTable", Static)!;
    foreach (var name in new[] { "Table", "GroupHashes" })
    {
      var field = manager.GetField(name, Static)!;
      Save(field);
      field.SetValue(null, Activator.CreateInstance(field.FieldType));
    }
    var locationType = typeof(LocationManager).Assembly.GetReferencedAssemblies()
      .Select(Assembly.Load).Select(assembly => assembly.GetType("Location")).First(type => type != null)!;
    var all = locationType.GetField("s_allLocations", Static)!;
    Save(all);
    var location = FormatterServices.GetUninitializedObject(locationType);
    locationType.GetField("m_noBuild", Instance)!.SetValue(location, true);
    var list = (IList)Activator.CreateInstance(all.FieldType)!;
    list.Add(location);
    all.SetValue(null, list);
    var requirements = typeof(ExpandWorldData.Spawn.Loader).GetField("Requirements", Static)!;
    Save(requirements);
    requirements.SetValue(null, Activator.CreateInstance(requirements.FieldType));
    harmony = new Harmony(nameof(ServerOnlyReviewTests) + Guid.NewGuid().ToString("N"));
    harmony.Patch(set, transpiler: new HarmonyMethod(typeof(ServerOnlyReviewTests), nameof(ManagedLocationChecks)));
    harmony.Patch(manager.GetMethod("GetLocationData", Static)!,
      prefix: new HarmonyMethod(typeof(ServerOnlyReviewTests), nameof(ExistingLocationData)));
    set.Invoke(null, new object[] { new List<LocationClientYaml> { new() { name = "NativeLocation", groups = "NativeGroup" } } });
    Assert.That(locationType.GetField("m_noBuild", Instance)!.GetValue(location), Is.EqualTo(serverOnly));
    Assert.That(LocationClientData.GetGroupHashes("NativeGroup"), Is.Not.Empty);
  }

  private static bool ExistingLocationData(ref LocationClientYaml? __result)
  {
    __result = new LocationClientYaml { name = "NativeLocation" };
    return false;
  }

  private static bool ManagedExists(object? value) => value != null;

  private static IEnumerable<CodeInstruction> ManagedLocationChecks(IEnumerable<CodeInstruction> instructions)
  {
    foreach (var code in instructions)
    {
      if (code.operand is MethodInfo method && method.Name == "GetComponentInParent")
      {
        var pop = new CodeInstruction(OpCodes.Pop);
        pop.labels.AddRange(code.labels);
        yield return pop;
        yield return new CodeInstruction(OpCodes.Ldnull);
        continue;
      }
      if (code.operand is MethodInfo called && called.DeclaringType?.FullName == "UnityEngine.Object" && called.Name == "op_Implicit")
        code.operand = AccessTools.Method(typeof(ServerOnlyReviewTests), nameof(ManagedExists));
      yield return code;
    }
  }
}
