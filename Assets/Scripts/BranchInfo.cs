using System;

namespace SVN.Core
{
    public enum NodeType
    {
        Trunk,
        Branch,
        Tag,
        Unknown
    }

    public readonly struct BranchInfo : IEquatable<BranchInfo>
    {
        public readonly string Name;
        public readonly NodeType Type;

        public BranchInfo(string name, NodeType type)
        {
            Name = name ?? string.Empty;
            Type = type;
        }

        public static readonly BranchInfo Trunk = new("trunk", NodeType.Trunk);
        public static readonly BranchInfo Unknown = new("unknown", NodeType.Unknown);

        public bool Equals(BranchInfo other) =>
            Type == other.Type && string.Equals(Name, other.Name, StringComparison.Ordinal);

        public override bool Equals(object obj) =>
            obj is BranchInfo other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(Name, Type);

        public static bool operator ==(BranchInfo left, BranchInfo right) => left.Equals(right);
        public static bool operator !=(BranchInfo left, BranchInfo right) => !left.Equals(right);

        public override string ToString() => $"{Type}:{Name}";
    }
}
