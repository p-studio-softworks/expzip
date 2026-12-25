using System.Globalization;
using System.Windows.Data;
using Expzip.Speed;

namespace Expzip.Ui;

/// <summary>
/// ベンチマークの評価 (<see cref="SpeedRating"/>) を、色の名前にする (#269)。色は名前で持つ (#122)。
/// </summary>
/// <remarks>評価しないもの (<see langword="null"/>) には色を付けない。</remarks>
internal sealed class SpeedRatingAccent : IValueConverter
{
    /// <summary>評価の色の名前。</summary>
    public static string? Key(SpeedRating? rating) => rating switch
    {
        null => null,
        SpeedRating.Comfortable => "EncryptedBrush",
        SpeedRating.SomewhatSlow => "CautionBrush",
        _ => "WarningBrush",
    };

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Key(value as SpeedRating?);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
