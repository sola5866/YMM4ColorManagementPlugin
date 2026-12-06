namespace YMM4ColorManagementPlugin.ToneLutPacker
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args is not [var input, var output])
            {
                Console.Error.WriteLine("Usage: ToneLutPacker input.cube output.rgba16f");
                return 2;
            }

            CstCubeLut.Write(input, output);
            return 0;
        }
    }
}
