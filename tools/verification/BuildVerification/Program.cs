if (args is ["--sdk-dir", var sdkDirectory] &&
    !string.IsNullOrWhiteSpace(sdkDirectory) && !sdkDirectory.StartsWith("--", StringComparison.Ordinal))
{
    try
    {
        BuildVerification.VerifySdkSurface(sdkDirectory);
        return 0;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

if (args is ["--shader-inventory"])
{
    BuildVerification.WriteShaderInventory();
    return 0;
}

if (args is not ["--ymm4-dir", var ymm4Directory] ||
    string.IsNullOrWhiteSpace(ymm4Directory) || ymm4Directory.StartsWith("--", StringComparison.Ordinal))
{
    Console.Error.WriteLine("Usage: BuildVerification --ymm4-dir <path> | --sdk-dir <path> | --shader-inventory");
    return 2;
}

return BuildVerification.Run(ymm4Directory);
