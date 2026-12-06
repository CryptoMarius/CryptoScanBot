using Avalonia.Controls;

using CryptoScanner.Core.Model;
using CryptoScanner.ViewModels;

using System.Windows.Input;

namespace CryptoScanner.Commands;

public abstract class CommandBase : ICommand
{
    public event EventHandler? CanExecuteChanged;

    /// <summary>
    /// Raises <see cref="CanExecuteChanged"/> so that the UI re-evaluates <see cref="CanExecute"/>.
    /// Call this from a subclass whenever the result of <see cref="CanExecute"/> changes.
    /// </summary>
    protected void RaiseCanExecuteChanged()
    {
        CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    public virtual bool CanExecute(object? parameter)
    {
        return true;
    }

    public abstract void Execute(object? parameter);

    // TODO: Fix the casing of the properties when all commands are finished
    internal class ParameterObjects
    {
        public DataGrid? datagrid = null;
        public Window? parentWindow = null;

        public SymbolViewModel? SymbolViewModel = null;
        public SignalViewModel? SignalViewModel = null;
        public LiveDataViewModel? LiveDataViewModel = null;
        public PositionViewModel? PositionViewModel = null;
        public LogViewModel? LogViewModel = null;

        public Core.Model.CryptoExchange? exchange;
        public CryptoSymbol? symbol = null;
        public CryptoInterval? interval = null;
        public CryptoSignal? signal = null;
        public CryptoPosition? position = null;
    }

    internal static bool GetObjectInformation(object? parameter, out ParameterObjects dto)
    {
        dto = new();
        if (parameter is (DataGrid _datagrid1, SignalViewModel signalViewModel, Window parentWindow1))
        {
            dto.datagrid = _datagrid1;
            dto.parentWindow = parentWindow1;
            dto.SignalViewModel = signalViewModel;
            dto.exchange = signalViewModel.Object.Symbol.Exchange;
            dto.symbol = signalViewModel.Object.Symbol;
            //dto.interval = signalViewModel.Object.Interval;
            // The zone interval for a strategy that trades a zone from a 1m signal (fvgladder)
            dto.interval = signalViewModel.Object.ChartInterval;
            dto.signal = signalViewModel.Object;
            return true;
        }

        if (parameter is (DataGrid _datagrid2, SymbolViewModel symbolViewModel, Window parentWindow2))
        {
            dto.datagrid = _datagrid2;
            dto.parentWindow = parentWindow2;
            dto.SymbolViewModel = symbolViewModel;
            dto.exchange = symbolViewModel.Object.Exchange;
            dto.symbol = symbolViewModel.Object;
            dto.interval = null; // reuse selected interval GlobalData.IntervalListPeriod[CryptoIntervalPeriod.interval5m];
            return true;
        }

        if (parameter is (DataGrid _datagrid3, LiveDataViewModel liveDataViewModel, Window parentWindow3))
        {
            dto.datagrid = _datagrid3;
            dto.parentWindow = parentWindow3;
            dto.LiveDataViewModel = liveDataViewModel;
            dto.exchange = liveDataViewModel.Object.Symbol.Exchange;
            dto.symbol = liveDataViewModel.Object.Symbol;
            dto.interval = liveDataViewModel.Object.Interval;
            return true;
        }

        if (parameter is (DataGrid _datagrid4, PositionViewModel positionViewModel, Window parentWindow4))
        {
            dto.datagrid = _datagrid4;
            dto.parentWindow = parentWindow4;
            dto.PositionViewModel = positionViewModel;
            dto.exchange = positionViewModel.Object.Symbol.Exchange;
            dto.symbol = positionViewModel.Object.Symbol;
            //dto.interval = positionViewModel.Object.Interval;
            dto.interval = positionViewModel.Object.ChartInterval;
            dto.position = positionViewModel.Object;
            return true;
        }

        if (parameter is (DataGrid _datagrid5, LogViewModel logViewModel, Window parentWindow5))
        {
            dto.datagrid = _datagrid5;
            dto.parentWindow = parentWindow5;
            dto.LogViewModel = logViewModel;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Every selected position of the grid (it allows a multi selection), or the clicked one alone
    /// when the selection somehow does not contain it.
    /// </summary>
    internal static List<CryptoPosition> GetSelectedPositions(ParameterObjects dto)
    {
        return GetSelectedPositionRows(dto).Select(row => row.Object).ToList();
    }

    /// <summary>
    /// The rows behind <see cref="GetSelectedPositions"/>, to refresh them afterwards. Call it on the
    /// UI thread (before the first await), the selection of the grid belongs to that thread.
    /// </summary>
    internal static List<PositionViewModel> GetSelectedPositionRows(ParameterObjects dto)
    {
        List<PositionViewModel> rows = dto.datagrid?.SelectedItems?.OfType<PositionViewModel>().ToList() ?? [];
        if (dto.PositionViewModel != null && !rows.Contains(dto.PositionViewModel))
            rows = [dto.PositionViewModel];
        return rows;
    }

    /// <summary>
    /// Every selected signal, or the clicked one alone when the selection does not contain it.
    /// </summary>
    internal static List<CryptoSignal> GetSelectedSignals(ParameterObjects dto)
    {
        List<SignalViewModel> rows = dto.datagrid?.SelectedItems?.OfType<SignalViewModel>().ToList() ?? [];
        if (dto.SignalViewModel != null && !rows.Contains(dto.SignalViewModel))
            rows = [dto.SignalViewModel];
        return rows.Select(row => row.Object).ToList();
    }

    /// <summary>
    /// The symbols of the selected rows, each once and in grid order, whatever the grid shows
    /// (symbols, signals, live data or positions). The clicked symbol alone when the selection does
    /// not contain the clicked row.
    /// </summary>
    internal static List<CryptoSymbol> GetSelectedSymbols(ParameterObjects dto)
    {
        object? clicked = (object?)dto.SymbolViewModel ?? (object?)dto.SignalViewModel ?? (object?)dto.LiveDataViewModel ?? dto.PositionViewModel;
        List<object> rows = dto.datagrid?.SelectedItems?.Cast<object>().ToList() ?? [];
        if (clicked != null && !rows.Contains(clicked))
            rows = [clicked];

        List<CryptoSymbol> symbols = [];
        foreach (object row in rows)
        {
            CryptoSymbol? symbol = row switch
            {
                SymbolViewModel vm => vm.Object,
                SignalViewModel vm => vm.Object.Symbol,
                LiveDataViewModel vm => vm.Object.Symbol,
                PositionViewModel vm => vm.Object.Symbol,
                _ => null,
            };
            if (symbol != null && !symbols.Contains(symbol))
                symbols.Add(symbol);
        }
        if (symbols.Count == 0 && dto.symbol != null)
            symbols.Add(dto.symbol);
        return symbols;
    }
}
