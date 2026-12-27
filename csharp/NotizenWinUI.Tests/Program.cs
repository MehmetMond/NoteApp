using NotizenWinUI.Tests;

Console.WriteLine("NotizenWinUI Automated 1:1 Parity & Win2D Pixel Verification Suite");
Console.WriteLine($"Repo Root: {TestRunner.FindRepoRoot()}");

var runner = new TestRunner();
RenderingRegressionTests.Register(runner);
BackupAndStorageTests.Register(runner);
ShapesAndGraphsTests.Register(runner);
TapeTextSelectionExportTests.Register(runner);
SmoothnessAndPerfTests.Register(runner);

return await runner.RunAllAsync();
