namespace Bayubai.Identity.Email;

// Thrown only when the message certainly did not go out; any other failure of a send may have delivered it.
internal sealed class EmailNotSentException(string message, Exception? innerException = null) : Exception(message, innerException);
