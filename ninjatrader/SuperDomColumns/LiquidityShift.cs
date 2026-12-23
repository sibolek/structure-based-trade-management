// LiquidityShift.cs - SuperDOM column for NinjaTrader 8
// Build 2026-12-22.3 - summary rows no longer depend on any depth setting.
//
// Splits every size REDUCTION on the ladder into three causes:
//   Fill - the size traded (executions printed at that price)
//   Move - the size left and the same size appeared at another price on the
//          same side almost immediately (a likely cancel/replace)
//   Gone - neither: pulled, or moved somewhere the ladder cannot show
//
// It is an ESTIMATE. Depth data is anonymous and aggregated, so a "move" is an
// inferred pair, never a confirmed one. The "~n" figure is a built-in control:
// how many contracts the same matching rule pairs at a deliberately wrong time.
// Moves are only worth reading when they clearly exceed it.
//
// Read-only. Submits no orders. Independent of the ExecutionOS P/S columns.

#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml.Serialization;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.SuperDom;
using NinjaTrader.Gui.Tools;
#endregion

namespace NinjaTrader.NinjaScript.SuperDomColumns
{
	public class LiquidityShiftColumn : SuperDomColumn
	{
		private readonly object			sync		= new object();
		private LiquidityShiftEngine	engine;
		private LiquidityShiftBook		bidBook;
		private LiquidityShiftBook		askBook;
		private Instrument				boundInstrument;
		private Timer					refreshTimer;
		private bool					stopped		= true;
		private bool					wasConnected;
		private bool					usingPlayback;
		private long					lastClock	= long.MinValue;

		private SolidColorBrush			fillText, upText, downText, goneText, dimText, upTint, downTint;
		private Pen						gridPen;
		private Typeface				typeFace;
		private double					fontSize	= 11;

		#region Lifecycle

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Name					= "Fill | Move | Gone";
				Description				= "Splits size leaving each price into filled, moved to another price, and gone. Estimated from anonymous depth.";
				DefaultWidth			= 170;
				PreviousWidth			= -1;
				IsDataSeriesRequired	= false;

				WindowSeconds			= 10;
				MoveMatchMs				= 5;
				FillMatchMs				= 250;
				MaxMoveTicks			= 8;
				MinMoveSize				= 2;
				ExactSizeOnly			= true;

				ShowSummary				= true;
				ShowGrid				= true;
				FillBrush				= Brushes.Gainsboro;
				UpBrush					= Brushes.LimeGreen;
				DownBrush				= Brushes.Tomato;
				GoneBrush				= Brushes.Goldenrod;
				GridBrush				= new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33));
			}
			else if (State == State.Configure)
			{
				BuildBrushes();
			}
			else if (State == State.Active)
			{
				lock (sync)
				{
					stopped = false;
					ResetAll();
					if (refreshTimer == null)
						refreshTimer = new Timer(OnRefresh, null, 100, 100);
				}
			}
			else if (State == State.Terminated)
			{
				lock (sync)
				{
					stopped = true;
					if (refreshTimer != null)
					{
						refreshTimer.Dispose();
						refreshTimer = null;
					}
				}
			}
		}

		public override void OnColumnLabelClicked(object sender, MouseButtonEventArgs e)
		{
			lock (sync)
			{
				if (engine != null)
					engine.ClearLedger();
			}
			OnPropertyChanged();
		}

		// Caller holds sync.
		private void ResetAll()
		{
			engine			= new LiquidityShiftEngine(WindowSeconds, FillMatchMs, MoveMatchMs, MaxMoveTicks, MinMoveSize, ExactSizeOnly);
			bidBook			= new LiquidityShiftBook(false);
			askBook			= new LiquidityShiftBook(true);
			boundInstrument	= SuperDom == null ? null : SuperDom.Instrument;
			lastClock		= long.MinValue;
		}

		private void OnRefresh(object ignored)
		{
			lock (sync)
			{
				if (stopped || engine == null)
					return;

				bool connected = SuperDom != null && SuperDom.IsConnected && !SuperDom.IsReloading;
				if (connected != wasConnected || (SuperDom != null && !ReferenceEquals(SuperDom.Instrument, boundInstrument)))
				{
					wasConnected = connected;
					ResetAll();
				}

				long now;
				if (connected && TryClock(out now))
					engine.Advance(now);
			}
			OnPropertyChanged();
		}

		#endregion

		#region Data

		// Caller holds sync. False when the clock restarted and state was reset.
		private bool TryClock(out long now)
		{
			bool playback = Connection.PlaybackConnection != null;
			now = playback
				? Connection.PlaybackConnection.Now.Ticks
				: (long)(System.Diagnostics.Stopwatch.GetTimestamp() * ((double)TimeSpan.TicksPerSecond / System.Diagnostics.Stopwatch.Frequency));

			if (lastClock != long.MinValue && (playback != usingPlayback || now < lastClock))
			{
				ResetAll();
				usingPlayback = playback;
				return false;
			}
			usingPlayback	= playback;
			lastClock		= now;
			return true;
		}

		private bool IsMine(Instrument instrument)
		{
			return SuperDom != null && SuperDom.Instrument != null && instrument != null
				&& instrument.FullName == SuperDom.Instrument.FullName;
		}

		private bool TryTick(double price, out long tick)
		{
			tick = 0;
			double size = SuperDom.Instrument.MasterInstrument.TickSize;
			if (size <= 0 || price <= 0 || double.IsNaN(price) || double.IsInfinity(price) || price == double.MaxValue)
				return false;
			tick = (long)Math.Round(price / size, MidpointRounding.AwayFromZero);
			return true;
		}

		protected override void OnMarketDepth(MarketDepthEventArgs e)
		{
			// Copy the platform's book first and release its lock before taking ours:
			// a provider can hold SyncMarketDepth while calling into this method.
			bool isAsk = e.MarketDataType == MarketDataType.Ask;
			if (!isAsk && e.MarketDataType != MarketDataType.Bid && !e.IsReset)
				return;

			List<LiquidityShiftRow> seed = null;
			if (!e.IsReset && NeedsSeed(isAsk) && IsMine(e.Instrument))
				seed = CopyPlatformBook(isAsk);

			lock (sync)
			{
				if (stopped || engine == null)
					return;

				if (e.IsReset)
				{
					ResetAll();
					return;
				}

				if (!IsMine(e.Instrument))
					return;

				long now;
				if (!TryClock(out now))
					return;

				LiquidityShiftBook book = isAsk ? askBook : bidBook;
				engine.BeforeEvent(isAsk, now);

				if (book.NeedsSeed)
				{
					if (seed == null)
						return;
					book.Seed(seed, now);
				}
				else
				{
					long tick = 0;
					bool removing = e.Operation == Operation.Remove;
					if (!removing)
					{
						if (e.Operation == Operation.Add && e.Price == 0 && e.Volume == 0)
							return;
						if (!TryTick(e.Price, out tick))
						{
							book.Invalidate();
							engine.DropBaseline(isAsk);
							return;
						}
					}

					LiquidityShiftOp op = removing ? LiquidityShiftOp.Remove
						: e.Operation == Operation.Add ? LiquidityShiftOp.Add : LiquidityShiftOp.Update;

					if (!book.Apply(op, e.Position, tick, e.Volume, now))
					{
						engine.DropBaseline(isAsk);
						return;
					}
				}

				// Rows overlap for a moment while the ladder shifts. Only compare
				// one well-formed book with the previous well-formed book.
				if (book.IsClean)
					engine.OnBook(isAsk, book.Rows, now);
			}
		}

		private bool NeedsSeed(bool isAsk)
		{
			lock (sync)
			{
				LiquidityShiftBook book = isAsk ? askBook : bidBook;
				return !stopped && book != null && book.NeedsSeed;
			}
		}

		private List<LiquidityShiftRow> CopyPlatformBook(bool isAsk)
		{
			if (SuperDom == null || SuperDom.MarketDepth == null || SuperDom.MarketDepth.Instrument == null)
				return null;

			List<LiquidityShiftRow> rows = new List<LiquidityShiftRow>();
			lock (SuperDom.MarketDepth.Instrument.SyncMarketDepth)
			{
				var source = isAsk ? SuperDom.MarketDepth.Asks : SuperDom.MarketDepth.Bids;
				for (int i = 0; i < source.Count; i++)
				{
					long tick;
					if (!TryTick(source[i].Price, out tick))
						return null;
					rows.Add(new LiquidityShiftRow(tick, source[i].Volume));
				}
			}
			return rows.Count == 0 ? null : rows;
		}

		protected override void OnMarketData(MarketDataEventArgs e)
		{
			if (e.MarketDataType != MarketDataType.Last || e.Volume <= 0)
				return;

			lock (sync)
			{
				if (stopped || engine == null || !IsMine(e.Instrument))
					return;

				long price, bid, ask, now;
				if (!TryTick(e.Price, out price) || !TryTick(e.Bid, out bid) || !TryTick(e.Ask, out ask) || bid >= ask)
					return;
				if (!TryClock(out now))
					return;

				if (price >= ask)
					engine.OnTrade(true, price, e.Volume, now);
				else if (price <= bid)
					engine.OnTrade(false, price, e.Volume, now);
			}
		}

		#endregion

		#region Render

		protected override void OnRender(DrawingContext dc, double renderWidth)
		{
			if (SuperDom == null || SuperDom.Instrument == null || SuperDom.IsReloading || renderWidth < 6)
				return;

			if (fillText == null)
				BuildBrushes();
			EnsureTypeface();

			Dictionary<long, LiquidityShiftCell> asks = null, bids = null;
			LiquidityShiftTotals askTotals = new LiquidityShiftTotals(), bidTotals = new LiquidityShiftTotals();
			long bestAsk = long.MaxValue, worstAsk = long.MaxValue, bestBid = long.MinValue, worstBid = long.MinValue;
			bool ready = false;

			lock (sync)
			{
				if (!stopped && engine != null)
				{
					asks		= engine.CopyCells(true);
					bids		= engine.CopyCells(false);
					askTotals	= engine.Totals(true);
					bidTotals	= engine.Totals(false);
					ready		= engine.TryRange(true, out bestAsk, out worstAsk) & engine.TryRange(false, out bestBid, out worstBid);
				}
			}

			double	rowH	= SuperDom.ActualRowHeight;
			double	size	= SuperDom.Instrument.MasterInstrument.TickSize;
			double	third	= renderWidth / 3.0;
			double	y		= 0;
			long	top		= long.MinValue, bottom = long.MaxValue;
			double	topY	= 0, bottomY = 0;

			List<long> ticks = new List<long>();
			lock (SuperDom.Rows)
			{
				foreach (PriceRow row in SuperDom.Rows)
				{
					long tick = (long)Math.Round(row.Price / size, MidpointRounding.AwayFromZero);
					if (tick > top)		{ top = tick; topY = y; }
					if (tick < bottom)	{ bottom = tick; bottomY = y; }
					ticks.Add(tick);
					y += rowH;
				}
			}

			// The outermost rows carry the totals and take the place of cell values
			// there. Hidden only when the inside market is almost at the ladder edge.
			const long margin	= 3;
			bool	topRow		= ShowSummary && ready && top != long.MinValue && top - bestAsk >= margin;
			bool	bottomRow	= ShowSummary && ready && top != long.MinValue && bestBid - bottom >= margin;

			if (ready)
			{
				for (int i = 0; i < ticks.Count; i++)
				{
					long tick = ticks[i];
					if ((topRow && tick == top) || (bottomRow && tick == bottom))
						continue;

					LiquidityShiftCell a, b;
					asks.TryGetValue(tick, out a);
					bids.TryGetValue(tick, out b);
					// Inside the spread both sides are empty now. Show the side that
					// was most active there: usually the level that was just taken out.
					bool useAsk = tick >= bestAsk || (tick > bestBid && Activity(a) >= Activity(b));
					DrawCell(dc, useAsk ? a : b, third, i * rowH, rowH);
				}
			}

			if (ShowSummary && !ready && top != long.MinValue)
				DrawText(dc, SuperDom.IsConnected ? "syncing" : "no data", 0, renderWidth, topY, rowH, dimText);
			if (topRow)
				DrawSummary(dc, "Offers", askTotals, renderWidth, topY, rowH);
			if (bottomRow)
				DrawSummary(dc, "Bids", bidTotals, renderWidth, bottomY, rowH);

			if (ShowGrid && gridPen != null && rowH > 0)
			{
				dc.DrawLine(gridPen, new Point(renderWidth - 0.5, 0), new Point(renderWidth - 0.5, y));
				for (double ry = rowH; ry < y - 0.5; ry += rowH)
					dc.DrawLine(gridPen, new Point(0, ry - 0.5), new Point(renderWidth, ry - 0.5));
			}
		}

		private static long Activity(LiquidityShiftCell c)
		{
			return c.Filled + c.MovedUp + c.MovedDown + c.Gone + c.ArrivedUp + c.ArrivedDown;
		}

		private void DrawCell(DrawingContext dc, LiquidityShiftCell cell, double third, double y, double rowH)
		{
			if (cell.Filled > 0)
				DrawText(dc, cell.Filled.ToString(CultureInfo.CurrentCulture), 0, third, y, rowH, fillText);

			long left		= cell.MovedUp + cell.MovedDown;
			long arrived	= cell.ArrivedUp + cell.ArrivedDown;
			if (left > 0 || arrived > 0)
			{
				bool	leaving	= left >= arrived;
				bool	up		= leaving ? cell.MovedUp >= cell.MovedDown : cell.ArrivedUp >= cell.ArrivedDown;
				string	text	= leaving ? (up ? "\u25B2" : "\u25BC") + left : "+" + arrived;
				dc.DrawRectangle(up ? upTint : downTint, null, new Rect(third, y, third, rowH));
				DrawText(dc, text, third, third, y, rowH, up ? upText : downText);
			}

			if (cell.Gone > 0)
				DrawText(dc, cell.Gone.ToString(CultureInfo.CurrentCulture), 2 * third, third, y, rowH, goneText);
		}

		private void DrawSummary(DrawingContext dc, string label, LiquidityShiftTotals t, double width, double y, double rowH)
		{
			string	text	= string.Format("{0} \u25B2{1} \u25BC{2} ~{3}", label, t.MovedUp, t.MovedDown, t.Chance);
			bool	real	= t.MovedUp + t.MovedDown > 2 * t.Chance && t.MovedUp != t.MovedDown;
			DrawText(dc, text, 0, width, y, rowH, !real ? dimText : t.MovedUp > t.MovedDown ? upText : downText);
		}

		private void DrawText(DrawingContext dc, string text, double x, double width, double y, double rowH, Brush brush)
		{
			FormattedText ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeFace, fontSize, brush)
			{
				MaxTextWidth	= Math.Max(1, width - 2),
				MaxLineCount	= 1,
				TextAlignment	= TextAlignment.Center,
				Trimming		= TextTrimming.CharacterEllipsis
			};
			dc.DrawText(ft, new Point(x + 1, y + Math.Max(0, (rowH - ft.Height) / 2)));
		}

		private static SolidColorBrush Solid(Brush source, Color fallback, byte alpha)
		{
			SolidColorBrush	s = source as SolidColorBrush;
			Color			c = s == null ? fallback : s.Color;
			SolidColorBrush	b = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
			b.Freeze();
			return b;
		}

		private void BuildBrushes()
		{
			Color gray	= Color.FromRgb(0x80, 0x80, 0x80);
			fillText	= Solid(FillBrush, gray, 255);
			upText		= Solid(UpBrush, gray, 255);
			downText	= Solid(DownBrush, gray, 255);
			goneText	= Solid(GoneBrush, gray, 255);
			dimText		= Solid(null, gray, 255);
			upTint		= Solid(UpBrush, gray, 40);
			downTint	= Solid(DownBrush, gray, 40);
			gridPen		= new Pen(Solid(GridBrush, gray, 255), 1);
			gridPen.Freeze();
		}

		private void EnsureTypeface()
		{
			if (typeFace != null)
				return;
			SimpleFont f = SuperDom.Font ?? new SimpleFont("Arial", 11);
			typeFace = new Typeface(new FontFamily(f.Family.ToString()),
				f.Italic ? FontStyles.Italic : FontStyles.Normal,
				f.Bold ? FontWeights.Bold : FontWeights.Normal,
				FontStretches.Normal);
			fontSize = f.Size;
		}

		#endregion

		#region Properties

		[Range(1, 60)]
		[Display(Name = "Rolling window (seconds)", Order = 1, GroupName = "1. Matching", Description = "How long each fill, move and pull stays in the totals.")]
		public int WindowSeconds { get; set; }

		[Range(1, 200)]
		[Display(Name = "Move match (ms)", Order = 2, GroupName = "1. Matching", Description = "Largest gap between size leaving one price and appearing at another. Wider finds more moves and more coincidences.")]
		public int MoveMatchMs { get; set; }

		[Range(0, 1000)]
		[Display(Name = "Fill match (ms)", Order = 3, GroupName = "1. Matching", Description = "Largest gap between a trade and the size reduction it explains.")]
		public int FillMatchMs { get; set; }

		[Range(1, 40)]
		[Display(Name = "Maximum move (ticks)", Order = 4, GroupName = "1. Matching")]
		public int MaxMoveTicks { get; set; }

		[Range(1, 1000)]
		[Display(Name = "Minimum move size", Order = 5, GroupName = "1. Matching", Description = "Smaller moves are ignored and counted as gone. Raise it when the ~ figure is high.")]
		public int MinMoveSize { get; set; }

		[Display(Name = "Exact size only", Order = 6, GroupName = "1. Matching", Description = "Pair only when the size that left equals the size that arrived. Off allows partial matches and far more coincidences.")]
		public bool ExactSizeOnly { get; set; }

		[Display(Name = "Show summary rows", Order = 1, GroupName = "2. Display", Description = "Offer totals on the top row, bid totals on the bottom row.")]
		public bool ShowSummary { get; set; }

		[Display(Name = "Draw grid lines", Order = 2, GroupName = "2. Display")]
		public bool ShowGrid { get; set; }

		[XmlIgnore]
		[Display(Name = "Filled color", Order = 3, GroupName = "2. Display")]
		public Brush FillBrush { get; set; }
		[Browsable(false)]
		public string FillBrushSerialize { get { return Serialize.BrushToString(FillBrush); } set { FillBrush = Serialize.StringToBrush(value); } }

		[XmlIgnore]
		[Display(Name = "Moved up color", Order = 4, GroupName = "2. Display")]
		public Brush UpBrush { get; set; }
		[Browsable(false)]
		public string UpBrushSerialize { get { return Serialize.BrushToString(UpBrush); } set { UpBrush = Serialize.StringToBrush(value); } }

		[XmlIgnore]
		[Display(Name = "Moved down color", Order = 5, GroupName = "2. Display")]
		public Brush DownBrush { get; set; }
		[Browsable(false)]
		public string DownBrushSerialize { get { return Serialize.BrushToString(DownBrush); } set { DownBrush = Serialize.StringToBrush(value); } }

		[XmlIgnore]
		[Display(Name = "Gone color", Order = 6, GroupName = "2. Display")]
		public Brush GoneBrush { get; set; }
		[Browsable(false)]
		public string GoneBrushSerialize { get { return Serialize.BrushToString(GoneBrush); } set { GoneBrush = Serialize.StringToBrush(value); } }

		[XmlIgnore]
		[Display(Name = "Grid color", Order = 7, GroupName = "2. Display")]
		public Brush GridBrush { get; set; }
		[Browsable(false)]
		public string GridBrushSerialize { get { return Serialize.BrushToString(GridBrush); } set { GridBrush = Serialize.StringToBrush(value); } }

		#endregion
	}

	#region Core logic (no NinjaTrader or UI types below this line)

	internal enum LiquidityShiftOp { Add, Update, Remove }

	internal struct LiquidityShiftRow
	{
		internal long Price, Size;
		internal LiquidityShiftRow(long price, long size) { Price = price; Size = size; }
	}

	internal struct LiquidityShiftCell
	{
		internal long Filled, MovedUp, MovedDown, Gone, ArrivedUp, ArrivedDown;
	}

	internal struct LiquidityShiftTotals
	{
		internal long Filled, MovedUp, MovedDown, Gone, Chance;
	}

	/// <summary>One side of the ladder, rebuilt from positional depth events.</summary>
	internal sealed class LiquidityShiftBook
	{
		private const long	MaxDirtyTicks	= TimeSpan.TicksPerSecond / 2;
		private readonly bool isAsk;
		private long		dirtySince		= long.MinValue;

		internal readonly List<LiquidityShiftRow> Rows = new List<LiquidityShiftRow>();
		internal bool NeedsSeed	{ get; private set; }
		internal bool IsClean	{ get; private set; }

		internal LiquidityShiftBook(bool isAsk) { this.isAsk = isAsk; NeedsSeed = true; }

		internal void Invalidate()
		{
			Rows.Clear();
			NeedsSeed	= true;
			IsClean		= false;
			dirtySince	= long.MinValue;
		}

		internal void Seed(List<LiquidityShiftRow> rows, long now)
		{
			Rows.Clear();
			Rows.AddRange(rows);
			NeedsSeed	= false;
			dirtySince	= long.MinValue;
			Check(now);
		}

		/// <summary>False when the event cannot belong to this book, so it must be reseeded.</summary>
		internal bool Apply(LiquidityShiftOp op, int position, long price, long size, long now)
		{
			if (position < 0 || size < 0 || position > Rows.Count || (op == LiquidityShiftOp.Remove && position == Rows.Count))
			{
				Invalidate();
				return false;
			}

			if (op == LiquidityShiftOp.Remove)
				Rows.RemoveAt(position);
			else if (op == LiquidityShiftOp.Add || position == Rows.Count)
				Rows.Insert(position, new LiquidityShiftRow(price, size));
			else
				Rows[position] = new LiquidityShiftRow(price, size);

			return Check(now);
		}

		private bool Check(long now)
		{
			IsClean = true;
			for (int i = 1; i < Rows.Count && IsClean; i++)
				IsClean = isAsk ? Rows[i].Price > Rows[i - 1].Price : Rows[i].Price < Rows[i - 1].Price;

			if (IsClean)
			{
				dirtySince = long.MinValue;
				return true;
			}
			if (dirtySince == long.MinValue)
				dirtySince = now;
			if (now - dirtySince <= MaxDirtyTicks)
				return true;

			Invalidate();		// overlap lasted too long to be a normal shift
			return false;
		}
	}

	/// <summary>Attributes size reductions to fills, moves or pulls over a rolling window.</summary>
	internal sealed class LiquidityShiftEngine
	{
		private sealed class Lot { internal long Time, Price, Size, Left, ControlLeft; }
		private struct Entry { internal long Time, Price, Filled, Up, Down, Gone, ArrivedUp, ArrivedDown, Chance; }

		private sealed class Side
		{
			internal readonly Dictionary<long, long>	Base	= new Dictionary<long, long>();
			internal bool								HasBase;
			internal long								Best, Worst;
			internal readonly List<LiquidityShiftRow>	Staged	= new List<LiquidityShiftRow>();
			internal bool								HasStaged;
			internal long								FirstStaged, LastEvent;
			internal readonly Queue<Lot>				Drops	= new Queue<Lot>();
			internal readonly LinkedList<Lot>			Adds	= new LinkedList<Lot>();
			internal readonly LinkedList<Lot>			Trades	= new LinkedList<Lot>();
			internal readonly Queue<Entry>				Ledger	= new Queue<Entry>();
			internal readonly Dictionary<long, LiquidityShiftCell> Cells = new Dictionary<long, LiquidityShiftCell>();
			internal LiquidityShiftTotals				Totals;
		}

		private const int		Capacity	= 100000;
		private const long		QuietGap	= 2 * TimeSpan.TicksPerMillisecond;
		private const long		LongestBurst = 20 * TimeSpan.TicksPerMillisecond;
		private readonly Side	asks = new Side(), bids = new Side();
		private readonly long	window, fillGap, moveGap, controlOffset, settle;
		private readonly int	maxTicks, minSize;
		private readonly bool	exact;
		private readonly List<long> scratch = new List<long>();

		internal LiquidityShiftEngine(int windowSeconds, int fillMs, int moveMs, int maxTicks, int minSize, bool exact)
		{
			window			= Math.Max(1, windowSeconds) * TimeSpan.TicksPerSecond;
			fillGap			= Math.Max(0, fillMs) * TimeSpan.TicksPerMillisecond;
			moveGap			= Math.Max(1, moveMs) * TimeSpan.TicksPerMillisecond;
			controlOffset	= 4 * moveGap;
			settle			= Math.Max(fillGap, controlOffset + moveGap);
			this.maxTicks	= Math.Max(1, maxTicks);
			this.minSize	= Math.Max(1, minSize);
			this.exact		= exact;
		}

		private Side Get(bool isAsk) { return isAsk ? asks : bids; }

		internal void DropBaseline(bool isAsk)
		{
			Side s = Get(isAsk);
			s.HasBase = false; s.HasStaged = false;
			s.Base.Clear(); s.Staged.Clear();
		}

		internal void ClearLedger()
		{
			for (int i = 0; i < 2; i++)
			{
				Side s = Get(i == 0);
				s.Ledger.Clear(); s.Cells.Clear(); s.Drops.Clear(); s.Adds.Clear(); s.Trades.Clear();
				s.Totals = new LiquidityShiftTotals();
			}
		}

		internal void OnTrade(bool isAsk, long price, long size, long now)
		{
			Side s = Get(isAsk);
			if (s.Trades.Count < Capacity)
				s.Trades.AddLast(new Lot { Time = now, Price = price, Size = size, Left = size });
		}

		/// <summary>
		/// Call on every depth event BEFORE it is applied. One ladder shift arrives as
		/// a burst of row updates, and a half-shifted ladder can look valid. So the
		/// book is compared only once the burst has gone quiet.
		/// </summary>
		internal void BeforeEvent(bool isAsk, long now)
		{
			Side s = Get(isAsk);
			if (s.HasStaged && (now - s.LastEvent >= QuietGap || now - s.FirstStaged >= LongestBurst))
				Commit(isAsk);
			s.LastEvent = now;
		}

		internal void OnBook(bool isAsk, List<LiquidityShiftRow> rows, long now)
		{
			Side s = Get(isAsk);
			if (rows.Count == 0)
			{
				DropBaseline(isAsk);
				return;
			}
			if (!s.HasStaged)
				s.FirstStaged = now;
			s.HasStaged = true; s.LastEvent = now;
			s.Staged.Clear();
			s.Staged.AddRange(rows);
		}

		private void Commit(bool isAsk)
		{
			Side s = Get(isAsk);
			List<LiquidityShiftRow> rows = s.Staged;
			long now = s.LastEvent;
			s.HasStaged = false;

			long best = rows[0].Price, worst = rows[rows.Count - 1].Price;
			if (s.HasBase)
			{
				// Only prices inside BOTH views can be compared. A level that scrolled
				// past the far edge has not been cancelled, it is just not visible.
				long edge = isAsk ? Math.Min(worst, s.Worst) : Math.Max(worst, s.Worst);
				scratch.Clear();
				foreach (long p in s.Base.Keys)
					scratch.Add(p);

				foreach (LiquidityShiftRow row in rows)
				{
					long before;
					bool had = s.Base.TryGetValue(row.Price, out before);
					if (had)
						scratch.Remove(row.Price);
					if (Inside(isAsk, row.Price, edge))
						Record(s, row.Price, row.Size - before, now);
				}
				foreach (long p in scratch)
					if (Inside(isAsk, p, edge))
						Record(s, p, -s.Base[p], now);
			}

			s.Base.Clear();
			foreach (LiquidityShiftRow row in rows)
				s.Base[row.Price] = row.Size;
			s.HasBase = true; s.Best = best; s.Worst = worst;
		}

		private static bool Inside(bool isAsk, long price, long edge) { return isAsk ? price <= edge : price >= edge; }

		private static void Record(Side s, long price, long change, long now)
		{
			if (change == 0 || s.Drops.Count >= Capacity || s.Adds.Count >= Capacity)
				return;
			long size = Math.Abs(change);
			Lot lot = new Lot { Time = now, Price = price, Size = size, Left = size, ControlLeft = size };
			if (change < 0)
				s.Drops.Enqueue(lot);
			else
				s.Adds.AddLast(lot);
		}

		internal void Advance(long now)
		{
			if (asks.HasStaged && now - asks.LastEvent >= QuietGap) Commit(true);
			if (bids.HasStaged && now - bids.LastEvent >= QuietGap) Commit(false);
			Settle(asks, now);
			Settle(bids, now);
		}

		private void Settle(Side s, long now)
		{
			while (s.Drops.Count > 0 && now - s.Drops.Peek().Time > settle)
			{
				Lot		drop	= s.Drops.Dequeue();
				Entry	e		= new Entry { Time = drop.Time, Price = drop.Price };

				// 1. Trades at this price explain the reduction first.
				for (LinkedListNode<Lot> n = s.Trades.First; n != null && drop.Left > 0; n = n.Next)
				{
					Lot t = n.Value;
					if (t.Price != drop.Price || t.Left <= 0 || Math.Abs(t.Time - drop.Time) > fillGap)
						continue;
					long take = Math.Min(t.Left, drop.Left);
					t.Left -= take; drop.Left -= take; e.Filled += take;
				}

				// 2. The same size appearing elsewhere at the same moment is a move.
				long wanted = drop.Left;
				Lot control = Find(s, drop, wanted, controlOffset, true);
				if (control != null)
				{
					long take = Math.Min(control.ControlLeft, wanted);
					control.ControlLeft -= take; e.Chance = take;
				}
				while (drop.Left > 0)
				{
					Lot add = Find(s, drop, drop.Left, 0, false);
					if (add == null)
						break;
					long take = Math.Min(add.Left, drop.Left);
					bool up = add.Price > drop.Price;
					add.Left -= take; drop.Left -= take;
					if (up) e.Up += take; else e.Down += take;
					Post(s, new Entry { Time = drop.Time, Price = add.Price, ArrivedUp = up ? take : 0, ArrivedDown = up ? 0 : take });
				}

				// 3. Whatever is left was pulled, or moved where the ladder cannot see.
				e.Gone = drop.Left;
				Post(s, e);
			}

			long stale = now - 2 * settle;
			while (s.Adds.First != null && s.Adds.First.Value.Time < stale)		s.Adds.RemoveFirst();
			while (s.Trades.First != null && s.Trades.First.Value.Time < stale)	s.Trades.RemoveFirst();
			while (s.Ledger.Count > 0 && now - s.Ledger.Peek().Time > window)
				Apply(s, s.Ledger.Dequeue(), -1);
		}

		private Lot Find(Side s, Lot drop, long wanted, long offset, bool control)
		{
			if (wanted < minSize)
				return null;
			Lot best = null;
			long bestGap = 0;
			for (LinkedListNode<Lot> n = s.Adds.First; n != null; n = n.Next)
			{
				Lot		a	= n.Value;
				long	gap	= Math.Abs(a.Time - drop.Time - offset);
				if (gap > moveGap)
				{
					if (a.Time - drop.Time - offset > moveGap)
						break;
					continue;
				}
				long left		= control ? a.ControlLeft : a.Left;
				long distance	= Math.Abs(a.Price - drop.Price);
				if (left < minSize || distance == 0 || distance > maxTicks || (exact && left != wanted))
					continue;
				if (best == null || gap < bestGap || (gap == bestGap && distance < Math.Abs(best.Price - drop.Price)))
				{
					best = a; bestGap = gap;
				}
			}
			return best;
		}

		private static void Post(Side s, Entry e)
		{
			s.Ledger.Enqueue(e);
			Apply(s, e, 1);
		}

		private static void Apply(Side s, Entry e, int sign)
		{
			LiquidityShiftCell c;
			s.Cells.TryGetValue(e.Price, out c);
			c.Filled += sign * e.Filled; c.MovedUp += sign * e.Up; c.MovedDown += sign * e.Down; c.Gone += sign * e.Gone;
			c.ArrivedUp += sign * e.ArrivedUp; c.ArrivedDown += sign * e.ArrivedDown;
			if (c.Filled == 0 && c.MovedUp == 0 && c.MovedDown == 0 && c.Gone == 0 && c.ArrivedUp == 0 && c.ArrivedDown == 0)
				s.Cells.Remove(e.Price);
			else
				s.Cells[e.Price] = c;
			s.Totals.Filled += sign * e.Filled; s.Totals.MovedUp += sign * e.Up; s.Totals.MovedDown += sign * e.Down;
			s.Totals.Gone += sign * e.Gone; s.Totals.Chance += sign * e.Chance;
		}

		internal Dictionary<long, LiquidityShiftCell> CopyCells(bool isAsk) { return new Dictionary<long, LiquidityShiftCell>(Get(isAsk).Cells); }
		internal LiquidityShiftTotals Totals(bool isAsk) { return Get(isAsk).Totals; }

		internal bool TryRange(bool isAsk, out long best, out long worst)
		{
			Side s = Get(isAsk);
			best = s.Best; worst = s.Worst;
			return s.HasBase;
		}
	}

	#endregion
}
