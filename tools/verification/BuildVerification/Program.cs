if (args is not ["--ymm4-dir", var ymm4Directory] ||
    string.IsNullOrWhiteSpace(ymm4Directory) || ymm4Directory.StartsWith("--", StringComparison.Ordinal))
{
    Console.Error.WriteLine("Usage: BuildVerification --ymm4-dir <path>");
    return 2;
}

return BuildVerification.Run(ymm4Directory);
