using CryptoScanner.Core.Enums;

using Dapper.Contrib.Extensions;

namespace CryptoScanner.Core.Model;

/// <summary>
/// Een step is de administratie van een geplaatste buy of sell order en het 
/// is een onderdeel van een PositionPart (een zogenaamde groep van orders)
/// </summary>
[Table("PositionStep")]
public class CryptoPositionStep
{
    [Key]
    public int Id { get; set; }
    public int PositionId { get; set; }
    public int PositionPartId { get; set; }

    public DateTime CreateTime { get; set; }
    public DateTime? CloseTime { get; set; }

    public CryptoOrderSide Side { get; set; } // (buy of sell)
    public CryptoOrderStatus Status { get; set; } // New, Filled, PartiallFilled
    public CryptoOrderType OrderType { get; set; } // (limit, stop limit, oco enz)
    public bool CancelInProgress { get; set; }

    public string? OrderId { get; set; } // Vanwege papertrading moet deze nullable zijn
    public string? Order2Id { get; set; } // Eventuele limit order  // not supported

    public decimal Price { get; set; } // Tevens de LimitPrice indien het een OCO is
    public decimal Quantity { get; set; }
    public decimal? StopPrice { get; set; } // not supported at this moment
    public decimal? StopLimitPrice { get; set; } // not supported at this moment

    public decimal AveragePrice { get; set; }
    public decimal QuantityFilled { get; set; }
    public decimal QuoteQuantityFilled { get; set; } // quote value

    public decimal RemainingDust { get; set; } // remainder because of tick sizes

    // Of we aan het trailen zijn (de order iedere keer een beetje verzetten)
    public CryptoTrailing Trailing { get; set; } // not supported at this moment (move to part?)

    // De commissie berekend vanuit de trades
    public decimal Commission { get; set; }
    public decimal CommissionBase { get; set; }
    public decimal CommissionQuote { get; set; }
    public string? CommissionAsset { get; set; }

    public bool IsCalculated { get; set; }


    /// <summary>
    /// Every column as it was last written by <see cref="Trader.TradeTools"/> when it persists the
    /// whole position. A field, so Dapper does not map it. Lets that persist skip the steps that did
    /// not change since (mostly the long closed and cancelled orders of a position).
    /// </summary>
    private object? persistedColumns;

    private object CurrentColumns()
        => (Id, PositionId, PositionPartId, CreateTime, CloseTime, Side, Status, OrderType, CancelInProgress,
            OrderId, Order2Id, Price, Quantity, StopPrice, StopLimitPrice, AveragePrice, QuantityFilled,
            QuoteQuantityFilled, RemainingDust, Trailing, (Commission, CommissionBase, CommissionQuote,
            CommissionAsset, IsCalculated));

    /// <summary>True when a column differs from what was last remembered by <see cref="MarkPersisted"/>.</summary>
    public bool ChangedSincePersisted() => persistedColumns == null || !persistedColumns.Equals(CurrentColumns());

    /// <summary>Remembers the columns as they are now written to the database.</summary>
    public void MarkPersisted() => persistedColumns = CurrentColumns();
}


public static class CryptoOrderStatusHelper
{
    public static bool IsFilled(this CryptoOrderStatus status)
    {
        // Het zijn nu twee statussen, vervelend..
        return status == CryptoOrderStatus.Filled || status == CryptoOrderStatus.PartiallyAndClosed;
    }
}