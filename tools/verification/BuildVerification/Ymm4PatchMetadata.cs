using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;

internal sealed class Ymm4PatchMetadata(string file, MetadataReader reader, List<string> errors)
{
    private static readonly SignatureNames names = new();
    private readonly Dictionary<string, TypeDefinitionHandle> types = reader.TypeDefinitions
        .ToDictionary(handle => names.GetTypeFromDefinition(reader, handle, 0), StringComparer.Ordinal);

    internal int TargetCount { get; private set; }
    internal int AnchorCount { get; private set; }

    internal void Method(string type, string name, BindingFlags flags, string returns, params string[] parameters)
    {
        TargetCount++;
        RequireSignature(type, name, flags, returns, parameters);
    }

    internal void Anchor(string type, string name, BindingFlags flags, string returns, params string[] parameters)
    {
        AnchorCount++;
        RequireSignature(type, name, flags, returns, parameters);
    }

    internal void SinglePublicConstructor(string type, string[]? parameters = null, bool anchor = false)
    {
        if (anchor)
        {
            AnchorCount++;
        }
        else
        {
            TargetCount++;
        }

        var constructors = Methods(type, ".ctor", BindingFlags.Public).ToArray();
        if (constructors.Length != 1 ||
            (parameters is not null && !constructors[0].DecodeSignature(names, null).ParameterTypes.SequenceEqual(parameters, StringComparer.Ordinal)))
        {
            var signature = parameters is null ? "" : $"({string.Join(", ", parameters)})";
            Error($"{type}::.ctor{signature}: expected a single public instance constructor.");
        }
    }

    internal void UniqueMethodName(string type, string name, BindingFlags flags)
    {
        if (Methods(type, name, flags).Count() != 1)
        {
            Error($"{type}::{name}: lookup by name requires a unique method.");
        }
    }

    internal void FieldType(string type, string fieldName, string expected)
    {
        var fields = types.TryGetValue(type, out var handle)
            ? reader.GetTypeDefinition(handle).GetFields().Select(reader.GetFieldDefinition)
            : Enumerable.Empty<FieldDefinition>();
        if (!fields.Any(field => reader.GetString(field.Name) == fieldName &&
            (field.Attributes & FieldAttributes.Static) == 0 &&
            (field.Attributes & FieldAttributes.FieldAccessMask) != FieldAttributes.Public &&
            field.DecodeSignature(names, null) == expected))
        {
            Error($"{type}::{fieldName}: expected a nonpublic instance field of type {expected}.");
        }
    }

    internal void BaseType(string type, string expected)
    {
        if (!types.TryGetValue(type, out var handle) ||
            names.TypeName(reader, reader.GetTypeDefinition(handle).BaseType) != expected)
        {
            Error($"{type}: expected base type {expected}.");
        }
    }

    private void RequireSignature(string type, string name, BindingFlags flags, string returns, string[] parameters)
    {
        var matches = Methods(type, name, flags).Count(method =>
        {
            var signature = method.DecodeSignature(names, null);
            return signature.GenericParameterCount == 0 && signature.ReturnType == returns &&
                (method.Attributes & MethodAttributes.Abstract) == 0 &&
                signature.ParameterTypes.SequenceEqual(parameters, StringComparer.Ordinal);
        });
        if (matches != 1)
        {
            var kind = (flags & BindingFlags.Static) != 0 ? "static" : "instance";
            Error($"{type}::{name}({string.Join(", ", parameters)}) -> {returns}: expected one {kind} method, found {matches}.");
        }
    }

    private IEnumerable<MethodDefinition> Methods(string type, string name, BindingFlags flags)
    {
        if (!types.TryGetValue(type, out var handle))
        {
            yield break;
        }

        bool requireStatic = (flags & BindingFlags.Static) != 0;
        foreach (var member in reader.GetTypeDefinition(handle).GetMethods())
        {
            var method = reader.GetMethodDefinition(member);
            var visibility = (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public
                ? BindingFlags.Public : BindingFlags.NonPublic;
            if (reader.GetString(method.Name) == name && (flags & visibility) != 0 &&
                ((method.Attributes & MethodAttributes.Static) != 0) == requireStatic)
            {
                yield return method;
            }
        }
    }

    private void Error(string message) => errors.Add($"{file}: {message}");

    // 型を CLR に解決せず、メタデータ上の完全名と引数構造から照合用の名前を組み立てる。
    internal sealed class SignatureNames : ISignatureTypeProvider<string, object?>
    {
        public string GetTypeFromDefinition(MetadataReader metadata, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var type = metadata.GetTypeDefinition(handle);
            var name = metadata.GetString(type.Name);
            var parent = type.GetDeclaringType();
            return parent.IsNil ? Qualify(metadata.GetString(type.Namespace), name)
                : GetTypeFromDefinition(metadata, parent, rawTypeKind) + "+" + name;
        }

        public string GetTypeFromReference(MetadataReader metadata, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var type = metadata.GetTypeReference(handle);
            var name = metadata.GetString(type.Name);
            return type.ResolutionScope.Kind == HandleKind.TypeReference
                ? GetTypeFromReference(metadata, (TypeReferenceHandle)type.ResolutionScope, rawTypeKind) + "+" + name
                : Qualify(metadata.GetString(type.Namespace), name);
        }

        public string GetTypeFromSpecification(MetadataReader metadata, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            metadata.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        internal string? TypeName(MetadataReader metadata, EntityHandle handle) => handle.Kind switch
        {
            HandleKind.TypeDefinition when !handle.IsNil => GetTypeFromDefinition(metadata, (TypeDefinitionHandle)handle, 0),
            HandleKind.TypeReference => GetTypeFromReference(metadata, (TypeReferenceHandle)handle, 0),
            HandleKind.TypeSpecification => GetTypeFromSpecification(metadata, null, (TypeSpecificationHandle)handle, 0),
            _ => null,
        };

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => "System." + typeCode;
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => $"{genericType}<{string.Join(", ", typeArguments)}>";
        public string GetGenericMethodParameter(object? genericContext, int index) => $"!!{index}";
        public string GetGenericTypeParameter(object? genericContext, int index) => $"!{index}";
        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[" + (shape.Rank == 1 ? "*" : new string(',', shape.Rank - 1)) + "]";
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetFunctionPointerType(MethodSignature<string> signature) => $"method {signature.ReturnType}*({string.Join(", ", signature.ParameterTypes)})";
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetPinnedType(string elementType) => elementType;

        private static string Qualify(string ns, string name) => ns.Length == 0 ? name : ns + "." + name;
    }
}
