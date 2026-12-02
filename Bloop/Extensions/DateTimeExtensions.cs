namespace Bloop.Extensions;

public static class DateTimeExtensions
{
    extension(DateTime dateTime)
    {
        // An unspecified kind is rejected because guessing between local and UTC would
        // silently shift the result by the machine's offset.
        public long ToUnixTimestampWithMilliseconds()
        {
            if (dateTime.Kind == DateTimeKind.Unspecified)
                throw new ArgumentException("The DateTime must be UTC or local, not unspecified", nameof(dateTime));

            return new DateTimeOffset(dateTime.ToUniversalTime()).ToUnixTimeMilliseconds();
        }
    }
}
