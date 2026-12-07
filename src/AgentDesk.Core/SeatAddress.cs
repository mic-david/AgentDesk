using System;
using System.Globalization;

namespace AgentDesk.Core;

// Shared source used by the broker and the native Windows workstation launcher.
public static class SeatAddress
{
    public const int MaxSeats=16;

    public static string Id(int number)
    {
        Validate(number);
        return "seat-"+number.ToString("D2",CultureInfo.InvariantCulture);
    }

    public static int Port(int number)
    {
        Validate(number);
        return number<=4 ? 17889+number : 18000+number;
    }

    public static bool TryNumber(string? id,out int number)
    {
        number=0;
        return id is {Length:7} && id.StartsWith("seat-",StringComparison.Ordinal) &&
            int.TryParse(id.AsSpan(5),NumberStyles.None,CultureInfo.InvariantCulture,out number) &&
            number is >=1 and <=MaxSeats && Id(number)==id;
    }

    private static void Validate(int number)
    {
        if(number is <1 or >MaxSeats) throw new ArgumentOutOfRangeException(nameof(number));
    }
}
