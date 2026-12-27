namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit { }

    internal sealed class RequiredMemberAttribute : Attribute { }

    internal sealed class CompilerFeatureRequiredAttribute : Attribute
    {
        public CompilerFeatureRequiredAttribute(string featureName) { }
    }
}
