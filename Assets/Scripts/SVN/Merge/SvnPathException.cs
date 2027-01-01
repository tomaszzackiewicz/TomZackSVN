using System;
using System.Runtime.Serialization;

namespace SVN.Core
{
    [Serializable]
    public class SvnPathException : Exception
    {
        public SvnPathException()
            : base("Invalid SVN path.")
        {
        }

        public SvnPathException(string message)
            : base(NormalizeMessage(message))
        {
        }

        public SvnPathException(string message, Exception innerException)
            : base(NormalizeMessage(message), innerException)
        {
        }

        protected SvnPathException(
            SerializationInfo info,
            StreamingContext context)
            : base(info, context)
        {
        }

        private static string NormalizeMessage(string message)
        {
            return string.IsNullOrWhiteSpace(message)
                ? "Invalid SVN path."
                : message.Trim();
        }
    }
}
