using System;

namespace SVN.Core
{
    public class SvnPathException : Exception
    {
        public SvnPathException(string message) : base(message) { }
    }
}