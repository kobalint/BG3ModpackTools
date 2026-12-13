using BG3ModpackTools.Core.Services;
using BG3ModpackTools.Tests;

if (args.Length >= 3 && string.Equals(args[0], "--verify-readonly", StringComparison.OrdinalIgnoreCase))
{
    return await RealDataReadOnlyVerifier.VerifyAsync(args[1], args[2]);
}

if (args.Length >= 2 && string.Equals(args[0], "--verify-downloads", StringComparison.OrdinalIgnoreCase))
{
    return await RealDataReadOnlyVerifier.VerifyDownloadsAsync(args[1]);
}

var tests = new (string Name, Func<Task> Run)[]
{
    ("LspkReaderTests", () => { LspkReaderTests.RunAll(); return Task.CompletedTask; }),
    ("ArchiveImportTests", ArchiveImportTests.RunAllAsync),
    ("ProfileSwitchTests", ProfileSwitchTests.RunAllAsync),
    ("LoadOrderReviewTests", LoadOrderReviewTests.RunAllAsync),
    ("MultiplayerVerifyTests", MultiplayerVerifyTests.RunAllAsync),
    ("ModpackSyncTests", ModpackSyncTests.RunAllAsync),
    ("GameProcessGuardTests", GameProcessGuardTests.RunAllAsync),
    ("ProfileExportTests", ProfileExportTests.RunAllAsync),
    ("ScriptExtenderTests", ScriptExtenderTests.RunAllAsync),
    ("AppUpdateTests", AppUpdateTests.RunAllAsync),
    ("ModSettingsExportParityTests", ModSettingsExportParityTests.RunAllAsync),
    ("GameBinModRecoveryTests", GameBinModRecoveryTests.RunAllAsync),
    ("LocalizationTests", () => { LocalizationTests.RunAll(); return Task.CompletedTask; })
};

// Isolate sandboxed unit test suites from any live Baldur's Gate 3 process on the developer's machine;
// GameProcessGuardTests and Quarantine checks explicitly override this scope when asserting blocking behavior.
using var testGuardScope = GameProcessGuard.OverrideForTests(Array.Empty<RunningGameProcess>);

int failed = 0;
foreach ((string name, Func<Task> run) in tests)
{
    try
    {
        await run();
        Console.WriteLine($"[PASS] {name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine($"[FAIL] {name}: {ex}");
    }
}

Console.WriteLine($"Summary: {tests.Length - failed}/{tests.Length} suites passed.");
return failed == 0 ? 0 : 1;
