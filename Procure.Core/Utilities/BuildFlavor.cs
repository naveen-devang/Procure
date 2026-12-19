namespace Procure.Utilities
{
    /// <summary>True only in a build made with -p:ProcureTestBuild=true (see Procure.Core.csproj).</summary>
    public static class BuildFlavor
    {
#if PROCURE_TEST_BUILD
        public static bool IsTestBuild => true;
#else
        public static bool IsTestBuild => false;
#endif
    }
}
