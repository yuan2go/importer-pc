using System.Runtime.CompilerServices;
using Ipc.Application.Contracts;

// Preserve the public log contract identity for existing application callers.
[assembly: TypeForwardedTo(typeof(SoftwareLogFacts))]
[assembly: TypeForwardedTo(typeof(SoftwareLogMatch))]
[assembly: TypeForwardedTo(typeof(SoftwareLogQuery))]
[assembly: TypeForwardedTo(typeof(SoftwareLogLocation))]
[assembly: TypeForwardedTo(typeof(SoftwareLogEntry))]
[assembly: TypeForwardedTo(typeof(SoftwareLogPage))]
[assembly: TypeForwardedTo(typeof(SoftwareLogContext))]
