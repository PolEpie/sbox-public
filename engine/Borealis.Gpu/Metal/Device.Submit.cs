using Borealis.Gpu.Metal;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Gpu
{
	/// <summary>
	/// The device's one queue: a <c>MTL4CommandQueue</c> whose timeline is a <c>MTLSharedEvent</c>. Each submission takes the next
	/// value; the queue signals it once the GPU finishes the submission's command buffer.
	/// </summary>
	internal sealed unsafe class DeviceQueue
	{
		readonly Device device;

		/// <summary>What it's for: every <see cref="QueueType"/> shares it.</summary>
		public readonly QueueType Type = QueueType.Graphics;
		public readonly object SubmitLock = new();

		/// <summary>Lists submitted with <see cref="Device.SubmitLater"/> that haven't been committed yet, in order.</summary>
		public readonly List<CommandList> Pending = new();

		/// <summary>The last value committed.</summary>
		public ulong Flushed;

		/// <summary>The last list held or submitted if it ended with a rendering scope suspended and nothing has resumed it yet.</summary>
		public CommandList Suspended;
		ulong submitted;
		ulong completed;

		public DeviceQueue( Device device ) => this.device = device;

		/// <summary>The last value taken.</summary>
		public ulong Submitted => Volatile.Read( ref submitted );

		/// <summary>The last value the GPU has reached, read now.</summary>
		public ulong Completed
		{
			get
			{
				var value = (ulong)ObjC.Send( device.Timeline, Sel.signaledValue );
				if ( value > Volatile.Read( ref completed ) ) Volatile.Write( ref completed, value );
				return value;
			}
		}

		/// <summary>The last value the GPU was seen to reach.</summary>
		public ulong CompletedSeen => Volatile.Read( ref completed );

		/// <summary>Whether the GPU has reached <paramref name="value"/>.</summary>
		public bool HasReached( ulong value ) => value == 0 || CompletedSeen >= value || Completed >= value;

		/// <summary>Take the next value.</summary>
		public ulong Next() => Interlocked.Increment( ref submitted );

		/// <summary>Give a value back after a submission that wasn't accepted (it was the last taken).</summary>
		public void GiveBack( ulong value ) => Interlocked.CompareExchange( ref submitted, value - 1, value );

		/// <summary>
		/// Wait until the GPU reaches <paramref name="value"/>; a device that stopped is taken as lost. The <see cref="Stopwatch"/>
		/// ticks it waited: 0 when the GPU was there already.
		/// </summary>
		public long Wait( ulong value )
		{
			if ( HasReached( value ) || device.IsLost ) return 0;
			var start = Stopwatch.GetTimestamp();
			device.WaitForTimeline( this, value );
			return Stopwatch.GetTimestamp() - start;
		}

		/// <summary>Wait up to <paramref name="milliseconds"/> for <paramref name="value"/>; true once it's reached.</summary>
		public bool WaitShared( ulong value, int milliseconds )
		{
			if ( HasReached( value ) ) return true;
			var reached = ObjC.Send( device.Timeline, Sel.waitUntilSignaledValue_timeoutMS_, (nint)value, milliseconds ) != 0;
			return reached || HasReached( value );
		}

		/// <summary>How far the queue has got, for the loss report.</summary>
		public string DescribeInFlight()
		{
			var taken = Submitted;
			var done = CompletedSeen;
			return $"{(taken > done ? taken - done : 0)} submissions in flight (first {(taken > done ? done + 1 : 0)})";
		}
	}

	/// <summary>
	/// A chunk of always-mapped upload memory a command list sub-allocates per-frame data from.
	/// </summary>
	internal sealed class UploadPage
	{
		public BufferHandle Buffer;
		public nint MtlBuffer;
		public nint Mapped;

		/// <summary>Where the page is on the GPU.</summary>
		public ulong Address;
		public long Size;
		public long Used;

		/// <summary>Its size's index in <see cref="CommandList.PageSizes"/>, or -1 for a page made for one big request.</summary>
		public int Class;
	}

	public sealed unsafe partial class Device
	{
		DeviceQueue graphicsQueue;
		DeviceQueue computeQueue;

		internal DeviceQueue QueueFor( QueueType type ) => graphicsQueue;

		/// <summary>What one frame in flight used: the command lists recorded in it and how far the queue had got when it closed.</summary>
		sealed class Frame
		{
			public ulong Graphics, Compute;
			public readonly List<CommandList> Lists = new();
		}

		Frame[] frames;
		Frame frame;
		readonly ConcurrentBag<CommandList>[] freeLists = [new(), new()];

		/// <summary>Free upload pages of each size (<see cref="CommandList.PageSizes"/>).</summary>
		internal readonly ConcurrentBag<UploadPage>[] FreePages = [new(), new(), new()];

		/// <summary>Bytes of upload pages there are, free or in lists.</summary>
		internal long UploadPageBytes;

		/// <summary>Upload pages lists have taken so far (made or recycled), for measuring.</summary>
		internal long UploadPagesTaken;

		/// <summary>Pages of the biggest size lists had to make since the last frame began, none being free.</summary>
		internal long UploadPageMisses;

		/// <summary>Pages of each size lists took, free or made, from any thread.</summary>
		internal readonly long[] UploadPagesTakenBySize = new long[3];

		/// <summary>Pages of each size made because none was free, from any thread.</summary>
		internal readonly long[] UploadPagesMadeBySize = new long[3];

		readonly List<SwapChain> swapChains = new();

		/// <summary>Frames begun so far; the first is 0. Read on any thread: frames may begin on a thread of their own.</summary>
		public ulong FrameNumber
		{
			get => Volatile.Read( ref frameNumber );
			private set => Volatile.Write( ref frameNumber, value );
		}

		ulong frameNumber;

		/// <summary>Which of the <see cref="FramesInFlight"/> slots the current frame uses.</summary>
		public int FrameSlot => (int)(FrameNumber % (ulong)FramesInFlight);

		/// <summary>
		/// Wait until the GPU has finished every frame before the current one, without sending anything of this one: what they
		/// used (their slots' per-frame memory) is free for this frame then.
		/// </summary>
		public void WaitForEarlierFrames()
		{
			for ( int i = 0; i < frames.Length; i++ )
			{
				if ( i == FrameSlot ) continue;
				graphicsQueue.Wait( frames[i].Graphics );
			}
		}

		void CreateFrames()
		{
			frames = new Frame[FramesInFlight];
			for ( int i = 0; i < frames.Length; i++ ) frames[i] = new Frame();
			frame = frames[0];
		}

		/// <summary>
		/// Close the current frame and start the next: wait until the GPU has finished the frame that last used this slot,
		/// then recycle its command lists and upload space, and free what's been destroyed since. Lists still recording are
		/// carried forward until submitted or discarded.
		/// </summary>
		public void BeginFrame()
		{
			frameThread = Environment.CurrentManagedThreadId;
			NotePeakDeviceLocal();
			SwitchFrame();
			CollectGarbage();
			TrimSpares();
			ApplySamplerSettings();
			ApplyReplacements();
			RelocateDraining();
		}

		/// <summary>
		/// Held while the frame switches (the carry, the flush, the new frame number), and by <see cref="BeginList"/> while it
		/// adds a list to the frame: frames may begin on a thread of their own while others record.
		/// </summary>
		readonly object frameSwitch = new();

		/// <summary>Called by <see cref="BeginFrame"/> once the frame switched, before it waits for the slot: for the tests.</summary>
		internal Action FrameSwitchedForTests { get; set; }

		void SwitchFrame()
		{
			Monitor.Enter( graphicsQueue.SubmitLock );
			Monitor.Enter( frameSwitch );
			try
			{
				CarryRecording();
				RememberEvent( "frame starts:", (long)FrameNumber + 1 );

				FlushLocked( graphicsQueue );
				frame.Graphics = graphicsQueue.Submitted;
				frame.Compute = frame.Graphics;

				// What was destroyed waits for the carried lists' frame as well: they may use it
				if ( carried.Count == 0 ) TagDestroyed();

				FrameNumber++;
				frame = frames[FrameSlot];
			}
			finally
			{
				Monitor.Exit( frameSwitch );
				Monitor.Exit( graphicsQueue.SubmitLock );
			}

			FrameSwitchedForTests?.Invoke();
			var waitStart = Stopwatch.GetTimestamp();
			graphicsQueue.Wait( frame.Graphics );
			Interlocked.Add( ref frameSlotWaitTicks, Stopwatch.GetTimestamp() - waitStart );

			// Lists another thread began in this frame since it switched stay; those of the frame that last used the slot go. On a
			// device taken as lost on a host timeout the wait returned without the GPU getting there: its lists stay
			var slotDone = !IsLost || graphicsQueue.HasReached( frame.Graphics );
			var recycle = recycling;
			lock ( frame.Lists )
			{
				for ( int i = 0; i < frame.Lists.Count; i++ )
				{
					if ( frame.Lists[i].Frame == FrameNumber || !slotDone ) continue;

					// Submitted after its frame closed (a DeferUploads scope or the engine's uploads spanning frames) and not done:
					// the wait above doesn't cover it. It goes with this frame, whose wait will
					if ( frame.Lists[i].Submitted.IsValid && !IsComplete( frame.Lists[i].Submitted ) )
					{
						frame.Lists[i].Frame = FrameNumber;
						continue;
					}

					recycle.Add( frame.Lists[i] );
					frame.Lists.RemoveAt( i-- );
				}

				frame.Lists.AddRange( carried );
			}

			carried.Clear();

			for ( int q = 0; q < freeLists.Length; q++ ) freeListsLow[q] = Math.Min( freeListsLow[q], freeLists[q].Count );
			foreach ( var list in recycle )
			{
				list.Recycle();
				freeLists[(int)list.Queue].Add( list );
			}

			recycle.Clear();
		}

		long frameSlotWaitTicks;

		/// <summary>
		/// <see cref="Stopwatch"/> ticks <see cref="BeginFrame"/> has spent waiting for the GPU to finish the frame whose slot it
		/// takes, added up: where the threads driving frames wait when the GPU is what limits the frame rate.
		/// </summary>
		public long FrameSlotWaitTicks => Interlocked.Read( ref frameSlotWaitTicks );

		// The frame's lists as BeginFrame recycles them, kept
		readonly List<CommandList> recycling = new();
		readonly List<CommandList> carried = new();

		/// <summary>Lists carried into the frame after the one they began in, for the tests.</summary>
		internal int ListsCarried { get; private set; }

		bool warnedCarried;

		/// <summary>
		/// Move still-recording lists to the next frame so their command buffers and upload pages aren't recycled before the
		/// GPU has finished the frame in which they are eventually submitted.
		/// </summary>
		void CarryRecording()
		{
			lock ( frame.Lists )
			{
				for ( int i = 0; i < frame.Lists.Count; i++ )
				{
					var list = frame.Lists[i];
					if ( !list.IsRecording ) continue;
					if ( list.Frame == FrameNumber ) ListsCarried++;
					carried.Add( list );
					frame.Lists.RemoveAt( i-- );
				}
			}

			if ( carried.Count > 0 && !warnedCarried )
			{
				warnedCarried = true;
				message?.Invoke( new DeviceMessage( MessageSeverity.Warning, "Borealis.Gpu.ListCarried", $"Frame {FrameNumber} closed while '{carried[0].Name}' was recording; it will go with the frame when it is submitted. Start frames before recording into them." ) );
			}
		}

		//
		// Spares: upload pages and command lists kept past what steady frames use are freed after a while
		//

		/// <summary>Free upload pages kept past what the last window of frames used at most: a 4 MiB spare.</summary>
		internal const int KeptFreeUploadPages = 1;

		/// <summary>Frames a free upload page has to go unused before it's freed.</summary>
		internal const ulong UploadPageIdleFrames = 300;

		/// <summary>Spare command lists kept however few frames use.</summary>
		internal const int KeptFreeCommandLists = 16;

		/// <summary>Free upload pages of every size, for tests.</summary>
		internal int FreePageCount => FreePages[0].Count + FreePages[1].Count + FreePages[2].Count;

		readonly int[] freePagesLow = [int.MaxValue, int.MaxValue, int.MaxValue];
		readonly int[] freeListsLow = [int.MaxValue, int.MaxValue];
		readonly int[] freeAtFrameStart = new int[3];
		readonly long[] takenAtFrameStart = new long[3];
		ulong trimFrom;
		int commandListsFreed;

		/// <summary>Spare command lists freed for going unused, for tests and reports.</summary>
		public int CommandListsFreed => commandListsFreed;

		/// <summary>Spare command lists of a queue, for tests.</summary>
		internal int FreeCommandLists( QueueType queue ) => freeLists[(int)queue].Count;

		void TrimSpares()
		{
			// The spare pages of each size: what was free when the last frame started less what lists took since
			for ( int c = 0; c < FreePages.Length; c++ )
			{
				var taken = Volatile.Read( ref UploadPagesTakenBySize[c] );
				var spare = freeAtFrameStart[c] - (int)(taken - takenAtFrameStart[c]);
				takenAtFrameStart[c] = taken;
				freeAtFrameStart[c] = FreePages[c].Count;
				freePagesLow[c] = Math.Min( freePagesLow[c], Math.Min( spare, freeAtFrameStart[c] ) );
			}

			if ( FrameNumber - trimFrom < UploadPageIdleFrames ) return;

			for ( int c = 0; c < FreePages.Length; c++ )
			{
				var excess = freePagesLow[c] - KeptFreeUploadPages;
				freePagesLow[c] = int.MaxValue;
				for ( int i = 0; i < excess && FreePages[c].TryTake( out var page ); i++ ) DestroyPage( page );
			}

			for ( int q = 0; q < freeLists.Length; q++ )
			{
				for ( int i = KeptFreeCommandLists; i < freeListsLow[q] && freeLists[q].TryTake( out var list ); i++ )
				{
					list.Destroy();
					commandListsFreed++;
				}

				freeListsLow[q] = int.MaxValue;
			}

			trimFrom = FrameNumber;
		}

		/// <summary>Destroy an upload page once the GPU is done with it.</summary>
		internal void DestroyPage( UploadPage page )
		{
			Interlocked.Add( ref UploadPageBytes, -page.Size );
			Destroy( page.Buffer );
		}

		//
		// Lists
		//

		/// <summary>
		/// A command list to record into. Pass it to <see cref="Submit"/> or <see cref="SubmitLater"/> when done, or call
		/// <see cref="CommandList.Discard"/> to give it up. The list is then recycled once its frame has finished on the GPU.
		/// </summary>
		public CommandList BeginCommandList( QueueType queue = QueueType.Graphics, string name = null ) => BeginList( queue, name, gate: true );

		CommandList BeginList( QueueType queue, string name, bool gate )
		{
			queue = QueueType.Graphics;
			if ( !freeLists[(int)queue].TryTake( out var list ) ) list = new CommandList( this, graphicsQueue, queue );

			try
			{
				list.Begin( name, gate );
			}
			catch
			{
				list.Destroy();
				throw;
			}

			// Not while another thread switches frames (BeginFrame): in the frame and with the frame number it's recycled by
			lock ( frameSwitch )
			{
				list.Frame = FrameNumber;
				lock ( frame.Lists ) frame.Lists.Add( list );
			}

			return list;
		}

		/// <summary>
		/// Submit a recorded command list, after the work in <paramref name="waits"/> (one queue executes in order, so they're
		/// all earlier submissions). With a swap chain, it also lets the image <see cref="SwapChain.Acquire"/> returned be
		/// presented. Returns the point on the timeline that's reached when it's done.
		/// </summary>
		public SyncPoint Submit( CommandList list, ReadOnlySpan<SyncPoint> waits = default, SwapChain swapChain = null )
		{
			var queue = graphicsQueue;
			lock ( queue.SubmitLock )
			{
				var value = 0ul;
				var accepted = false;
				try
				{
					list.EndForSubmit();
					ThrowIfLost( "Submit" );

					// A second submission for the same acquired image would present what the first drew over: it goes as an
					// ordinary submission
					if ( swapChain is not null && swapChain.SubmitsForImage > 0 )
					{
						swapChain.RepeatedSubmits++;
						RememberEvent( "repeated submission for a swap chain image:", swapChain.SubmitsForImage );
						Warn( "Borealis.Gpu.RepeatedSwapChainSubmit", "A swap chain image was submitted for twice before it was presented; the second went as an ordinary submission" + (swapChain.RepeatedSubmits == 1 ? " (first time, from:\n" + Environment.StackTrace + ")" : "") );
						swapChain = null;
					}

					if ( swapChain is not null && !swapChain.HasImage ) throw new InvalidOperationException( "The swap chain has no acquired image to submit for" );

					var held = queue.Pending.Count;
					PairScopes( queue, list );
					value = queue.Next();
					Remember( queue, value, list, held );

					// Lists waiting to go with this one go first, in order, each with the value it took
					CommitPending( queue, counting: false );
					Commit( queue, list, value );
					accepted = true;

					// A scope it leaves suspended ends in this submission: nothing after it can resume it
					if ( list.EndsSuspended ) Interlocked.Increment( ref scopePairings );

					Interlocked.Increment( ref submissions );
					Volatile.Write( ref queue.Flushed, value );
					var point = new SyncPoint( list.Queue, value );
					swapChain?.NoteSubmitted();

					ApplyLayouts( list );
					return list.Submitted = point;
				}
				catch when ( !accepted )
				{
					if ( value != 0 ) queue.GiveBack( value );
					throw;
				}
				finally
				{
					list.LeaveGate();
				}
			}
		}

		/// <summary>
		/// Submit a recorded command list to go to the GPU with the next submission to its queue: one submission of many lists
		/// runs without a gap between them. It's ordered after everything submitted before it like any other. It reaches the GPU
		/// with the next <see cref="Submit"/> or <see cref="Flush()"/>, or when anything waits for it (<see cref="Wait"/>,
		/// <see cref="WaitIdle"/>, <see cref="BeginFrame"/>). Returns the point reached when it's done.
		/// </summary>
		public SyncPoint SubmitLater( CommandList list )
		{
			var queue = graphicsQueue;
			lock ( queue.SubmitLock )
			{
				list.EndForSubmit();
				var value = queue.Next();
				PairScopes( queue, list );
				Remember( queue, value, list, -1 );
				list.Value = value;
				queue.Suspended = list.EndsSuspended ? list : null;
				queue.Pending.Add( list );
				ApplyLayouts( list );
				list.LeaveGate();
				return list.Submitted = new SyncPoint( list.Queue, value );
			}
		}

		/// <summary>
		/// Pairings the device would make between submitted lists (<see cref="RenderingFlags"/>): a scope left suspended that the
		/// next list doesn't resume with matching targets, or one resumed that nothing left suspended. Vulkan adds an empty
		/// rendering scope to each; a scope here is a pass of its own, so they are only counted. For profiling and tests.
		/// </summary>
		public long ScopePairings => Interlocked.Read( ref scopePairings );

		long scopePairings;

		// Before a list goes after the pending ones (under the queue's submit lock): count the scopes the one before left suspended
		// that this doesn't resume, and the one this resumes that nothing left suspended
		void PairScopes( DeviceQueue queue, CommandList list )
		{
			var open = queue.Suspended;
			queue.Suspended = null;
			if ( open is not null && !(list.StartsResumed && open.SuspendedKey == list.ResumedKey) )
			{
				Interlocked.Increment( ref scopePairings );
				open = null;
			}

			if ( list.StartsResumed && open is null ) Interlocked.Increment( ref scopePairings );
		}

		/// <summary>Submit every list <see cref="SubmitLater"/> is holding.</summary>
		public void Flush() => Flush( graphicsQueue );

		void Flush( DeviceQueue queue )
		{
			lock ( queue.SubmitLock ) FlushLocked( queue );
		}

		void FlushLocked( DeviceQueue queue )
		{
			if ( queue.Pending.Count == 0 ) return;
			CommitPending( queue );
		}

		// Commit the held lists in order (under the queue's submit lock); a lost device takes nothing
		void CommitPending( DeviceQueue queue, bool counting = true )
		{
			if ( queue.Pending.Count == 0 ) return;

			// A scope the last list left suspended ends in this submission
			if ( queue.Suspended is not null )
			{
				Interlocked.Increment( ref scopePairings );
				queue.Suspended = null;
			}

			var last = 0ul;
			foreach ( var list in queue.Pending )
			{
				last = list.Value;
				if ( IsLost ) list.Abandon();
				else Commit( queue, list, list.Value );
			}

			queue.Pending.Clear();
			if ( counting && !IsLost ) Interlocked.Increment( ref submissions );
			Volatile.Write( ref queue.Flushed, IsLost ? queue.Submitted : last );
		}

		// Commit a list's command buffer: the queue signals its value once the GPU is done with it
		void Commit( DeviceQueue queue, CommandList list, ulong value )
		{
			var buffer = list.TakeBuffer();
			CommitResidency();
			var options = CommitFeedback.NewOptions( FeedbackBlock );
			ObjC.Send( CommandQueue, Sel.commit_count_options_, (nint)(&buffer), 1, options );
			ObjC.Release( options );
			ObjC.Send( CommandQueue, Sel.signalEvent_value_, Timeline, (nint)value );
		}

		// The last lists submitted, for what was in flight when the device is lost (DescribeRecentSubmissions)
		readonly (ulong Value, string Name, int HeldBefore, long Ticks, long Detail)[] recentSubmissions = new (ulong, string, int, long, long)[1024];
		int recentNext;

		/// <summary>
		/// Note something that isn't a submission among them (an acquire, a present, a frame starting), for loss reports.
		/// <paramref name="what"/> is a constant, so nothing is made each frame: it's joined with <paramref name="detail"/> in the report.
		/// </summary>
		internal void RememberEvent( string what, long detail )
		{
			lock ( recentSubmissions )
			{
				recentSubmissions[recentNext] = (graphicsQueue.Submitted, what, -2, Stopwatch.GetTimestamp(), detail);
				recentNext = (recentNext + 1) % recentSubmissions.Length;
			}
		}

		void Remember( DeviceQueue queue, ulong value, CommandList list, int heldBefore )
		{
			lock ( recentSubmissions )
			{
				recentSubmissions[recentNext] = (value, list.Name, heldBefore, Stopwatch.GetTimestamp(), 0);
				recentNext = (recentNext + 1) % recentSubmissions.Length;
				list.SubmitOrder = ++submitOrder;
				Tally( list );
			}
		}

		/// <summary>
		/// What the lists submitted so far recorded, added up (<see cref="CommandList.Counts"/>): lists, rendering scopes begun
		/// (resumed ones included), barrier calls, those that wait for every stage, and resumed scopes. For profiling: take the
		/// difference over a run of frames.
		/// </summary>
		public (long Lists, long Scopes, long Barriers, long FullBarriers, long Resumed) Recorded
		{
			get { lock ( recentSubmissions ) return recorded; }
		}

		(long Lists, long Scopes, long Barriers, long FullBarriers, long Resumed) recorded;

		/// <summary>What the barrier calls of the lists submitted so far held, added up (<see cref="CommandList.BarrierDetail"/>).</summary>
		public BarrierCounts RecordedBarriers
		{
			get { lock ( recentSubmissions ) return recordedBarriers; }
		}

		BarrierCounts recordedBarriers;
		long submitOrder;

		void Tally( CommandList list )
		{
			var c = list.Counts;
			recorded = (recorded.Lists + 1, recorded.Scopes + c.Scopes, recorded.Barriers + c.Barriers, recorded.FullBarriers + c.FullBarriers, recorded.Resumed + c.Resumed);
			recordedBarriers.Add( list.BarrierDetail );
			if ( TimesBarriers ) CollectionsMarshal.GetValueRefOrAddDefault( barriersByList, list.Name ?? "", out _ ).Add( list.BarrierDetail );
		}

		readonly Dictionary<string, BarrierCounts> barriersByList = new();

		/// <summary>
		/// What the barrier calls of the lists submitted while <see cref="TimesBarriers"/> held, added up by list name, and start
		/// again.
		/// </summary>
		public Dictionary<string, BarrierCounts> TakeBarriersByList()
		{
			lock ( recentSubmissions )
			{
				var taken = new Dictionary<string, BarrierCounts>( barriersByList );
				barriersByList.Clear();
				return taken;
			}
		}

		/// <summary>Whether command lists time their barrier calls (<see cref="BarrierTicks"/>).</summary>
		public bool TimesBarriers { get; set; }

		long barrierTicks;

		/// <summary><see cref="Stopwatch"/> ticks spent in barrier calls while <see cref="TimesBarriers"/>.</summary>
		public long BarrierTicks => Interlocked.Read( ref barrierTicks );

		internal void AddBarrierTicks( long ticks ) => Interlocked.Add( ref barrierTicks, ticks );

		/// <summary>
		/// For after the device is lost: the queue's timeline, then the last lists submitted, oldest first, each with its
		/// timeline value and when it was submitted (a list held for one submission is "held"; one submitted directly says how
		/// many held lists went with it).
		/// </summary>
		public string DescribeRecentSubmissions()
		{
			var text = new System.Text.StringBuilder();
			text.Append( $"memory: {DescribeMemory()}; " );
			text.Append( $"queue: submitted {graphicsQueue.Submitted}, flushed {Volatile.Read( ref graphicsQueue.Flushed )}, completed {graphicsQueue.CompletedSeen} when last read; {graphicsQueue.DescribeInFlight()}" );
			lock ( recentSubmissions )
			{
				var now = Stopwatch.GetTimestamp();
				var completed = graphicsQueue.CompletedSeen;
				for ( int i = 0; i < recentSubmissions.Length; i++ )
				{
					var (value, name, held, ticks, detail) = recentSubmissions[(recentNext + i) % recentSubmissions.Length];
					if ( name is null && value == 0 ) continue;
					if ( i < recentSubmissions.Length - 48 && value + 4 <= completed ) continue;
					if ( held == -2 )
					{
						text.Append( $"\n  {name} {detail}, after {value} ({Stopwatch.GetElapsedTime( ticks, now ).TotalMilliseconds:F0} ms ago)" );
						continue;
					}

					text.Append( $"\n  {value} {name} ({(held < 0 ? "held" : $"with {held} held")}, {Stopwatch.GetElapsedTime( ticks, now ).TotalMilliseconds:F0} ms ago) {(completed >= value ? "done" : "not seen done")}" );
				}
			}

			return text.ToString();
		}

		/// <summary>Submissions made to the GPU so far. For profiling and tests.</summary>
		public long Submissions => Interlocked.Read( ref submissions );

		long submissions;

		/// <summary>Wait on the CPU until the GPU reaches <paramref name="point"/>.</summary>
		public void Wait( SyncPoint point ) => WaitFor( point, QueueWaitReason.Caller );

		// As Wait, counted as reason (QueueWaitTicksFor)
		internal void WaitFor( SyncPoint point, QueueWaitReason reason )
		{
			var queue = graphicsQueue;
			if ( point.Value > Volatile.Read( ref queue.Flushed ) ) Flush( queue );
			Waited( reason, queue.Wait( point.Value ) );
		}

		/// <summary>Whether the GPU has reached <paramref name="point"/>.</summary>
		public bool IsComplete( SyncPoint point ) => graphicsQueue.HasReached( point.Value );

		/// <summary>
		/// Whether the GPU has finished frame <paramref name="frameNumber"/> (a <see cref="FrameNumber"/>): it has closed, and the
		/// queue has reached where it had got when it closed. Never waits. For reading what a frame's lists copied to the CPU.
		/// </summary>
		public bool IsFrameComplete( ulong frameNumber )
		{
			lock ( frameSwitch )
			{
				var now = FrameNumber;
				if ( frameNumber >= now ) return false;

				// Its slot keeps where the queue had got until the frame that uses it next closes; one before that began only
				// once the GPU had finished it
				if ( now - frameNumber > (ulong)FramesInFlight ) return true;
				var closed = frames[(int)(frameNumber % (ulong)FramesInFlight)];
				return graphicsQueue.HasReached( closed.Graphics );
			}
		}

		/// <summary>The last point sent to the GPU on a queue: lists waiting to go with the next submission aren't in it.</summary>
		public SyncPoint LastFlushed( QueueType queue ) => new( queue, Volatile.Read( ref graphicsQueue.Flushed ) );

		/// <summary>
		/// Wait on the CPU until the GPU reaches <paramref name="point"/>, which must have been sent to it (<see cref="LastFlushed"/>),
		/// or until <paramref name="timeout"/> passes: true once it has (or the device is lost), false on the timeout.
		/// </summary>
		public bool TryWait( SyncPoint point, TimeSpan timeout )
		{
			var queue = graphicsQueue;
			if ( IsLost || queue.HasReached( point.Value ) ) return true;
			if ( point.Value > Volatile.Read( ref queue.Flushed ) ) throw new InvalidOperationException( $"{queue.Type} {point.Value} hasn't been sent to the GPU" );

			return queue.WaitShared( point.Value, (int)Math.Clamp( timeout.TotalMilliseconds, 0, int.MaxValue ) ) || IsLost;
		}

		/// <summary>The last point submitted to a queue.</summary>
		public SyncPoint LastSubmitted( QueueType queue ) => new( queue, graphicsQueue.Submitted );

		/// <summary>The last value committed on the graphics queue.</summary>
		internal ulong GraphicsFlushed => Volatile.Read( ref graphicsQueue.Flushed );

		/// <summary>Wait for the graphics queue to reach <paramref name="value"/>.</summary>
		internal void WaitGraphics( ulong value ) => graphicsQueue.Wait( value );

		internal void Register( SwapChain swapChain )
		{
			lock ( swapChains ) swapChains.Add( swapChain );
		}

		internal void Unregister( SwapChain swapChain )
		{
			lock ( swapChains ) swapChains.Remove( swapChain );
		}

		//
		// Copies outside any frame, which wait
		//

		// A thread's deferred uploads (DeferUploads): its writes on this device go into one list, not a submission each
		[ThreadStatic] static Device deferringDevice;
		[ThreadStatic] static CommandList deferredList;

		/// <summary>
		/// Until the scope is disposed, this thread's <see cref="WriteBuffer"/> and <see cref="WriteTexture"/> on this device are
		/// recorded into one list rather than each submitted and waited for. Disposing it ends the list with a barrier that makes
		/// the writes visible to everything after it and sends it with the next submission (<see cref="SubmitLater"/>), so work
		/// submitted after it reads them. A scope inside another on the same thread shares the outer one.
		/// </summary>
		public UploadScope DeferUploads()
		{
			if ( deferringDevice is not null ) return default;
			deferringDevice = this;
			return new UploadScope( this );
		}

		/// <summary>See <see cref="DeferUploads"/>.</summary>
		public readonly struct UploadScope : IDisposable
		{
			readonly Device device;

			internal UploadScope( Device device ) => this.device = device;

			/// <summary>Send what the scope recorded with the next submission.</summary>
			public void Dispose()
			{
				if ( device is null ) return;
				var list = deferredList;
				deferringDevice = null;
				deferredList = null;
				if ( list is null ) return;

				try
				{
					list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead );
				}
				catch
				{
					list.Discard();
					throw;
				}

				device.SubmitLater( list );
			}
		}

		// The list this thread's writes go into while it defers them, or null
		CommandList DeferredUploads()
		{
			if ( deferringDevice != this ) return null;
			if ( deferredList is not null ) return deferredList;

			var list = BeginCommandList( QueueType.Graphics, "Deferred uploads" );
			list.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite );
			return deferredList = list;
		}

		/// <summary>
		/// The list this thread's writes go into in a <see cref="DeferUploads"/> scope (begun on first use), or null outside one:
		/// for other loading work (a new texture's clear) to go with them rather than in a submission of its own.
		/// </summary>
		public CommandList DeferredList => DeferredUploads();

		long deferredBytes;

		/// <summary>Bytes written in <see cref="DeferUploads"/> scopes so far, for capping how much a frame uploads.</summary>
		public long DeferredUploadBytes => Interlocked.Read( ref deferredBytes );

		/// <summary>
		/// Copy <paramref name="data"/> into a buffer at <paramref name="offset"/> now, and wait for it (or, in a
		/// <see cref="DeferUploads"/> scope, with the scope's list). For loading; per-frame data goes through
		/// <see cref="CommandList.UpdateBuffer"/>. The caller must synchronize uses of the destination range.
		/// Mapped buffers are written directly by the CPU; the caller must ensure no in-flight work uses that range.
		/// </summary>
		public void WriteBuffer( BufferHandle buffer, ReadOnlySpan<byte> data, long offset = 0 )
		{
			ref var record = ref Get( buffer );
			ArgumentOutOfRangeException.ThrowIfNegative( offset );
			ArgumentOutOfRangeException.ThrowIfGreaterThan( offset, record.Size );
			ArgumentOutOfRangeException.ThrowIfGreaterThan( (long)data.Length, record.Size - offset, nameof( data ) );

			if ( record.Memory.Mapped != 0 )
			{
				data.CopyTo( new Span<byte>( (void*)(record.Memory.Mapped + (nint)offset), data.Length ) );
				return;
			}

			if ( DeferredUploads() is { } deferred )
			{
				deferred.UpdateBuffer( buffer, data, offset );
				Interlocked.Add( ref deferredBytes, data.Length );
				return;
			}

			var list = BeginCommandList( QueueType.Graphics, "WriteBuffer" );
			try
			{
				list.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite );
				list.UpdateBuffer( buffer, data, offset );
			}
			catch
			{
				list.Discard();
				throw;
			}

			SubmitAndRecycle( list );
		}

		/// <summary>
		/// Submit a list, wait for it, and recycle it at once rather than with its frame: a load that writes many textures
		/// before the first frame would otherwise keep every write's upload memory until then.
		/// </summary>
		void SubmitAndRecycle( CommandList list )
		{
			var point = Submit( list );
			Wait( point );
			TryRecycle( list, point );
		}

		/// <summary>
		/// Recycle a list submitted at <paramref name="submitted"/> (what <see cref="Submit"/> returned) now rather than with its
		/// frame, once the GPU has finished it. False when it hasn't, or the list began before the current frame (its frame
		/// recycles it).
		/// </summary>
		public bool TryRecycle( CommandList list, SyncPoint submitted )
		{
			if ( !submitted.IsValid || !IsComplete( submitted ) ) return false;

			// Under the frame switch, and only a list begun in the current frame: never one a switch going on is recycling
			lock ( frameSwitch )
			{
				lock ( frame.Lists )
				{
					if ( list.Submitted != submitted || list.Frame != FrameNumber || !frame.Lists.Remove( list ) ) return false;
				}
			}

			list.Recycle();
			freeLists[(int)list.Queue].Add( list );
			return true;
		}

		/// <summary>Copy <paramref name="data"/> into a buffer, with the same synchronization requirements as the byte overload.</summary>
		public void WriteBuffer<T>( BufferHandle buffer, ReadOnlySpan<T> data, long offset = 0 ) where T : unmanaged => WriteBuffer( buffer, MemoryMarshal.AsBytes( data ), offset );

		/// <summary>
		/// Fill one mip of one layer of a texture now, from tightly packed rows, and wait (or, in a <see cref="DeferUploads"/>
		/// scope, with the scope's list). It's left in <see cref="ImageLayout.ShaderRead"/>, after <paramref name="from"/>
		/// (Undefined for a new texture, which is also what discards the rest of its contents).
		/// </summary>
		public void WriteTexture( TextureHandle texture, ReadOnlySpan<byte> data, int mip = 0, int layer = 0, ImageLayout from = ImageLayout.Undefined )
		{
			var info = InfoOf( texture );
			WriteTextureRows( texture, data, mip, layer, 0, Math.Max( info.Height >> mip, 1 ), from );
		}

		/// <summary>
		/// As <see cref="WriteTexture"/>, only the band of a 2D mip's <paramref name="height"/> texel rows from <paramref name="y"/>
		/// (a multiple of the format's block height): a mip written a band at a time, each band after the first from
		/// <see cref="ImageLayout.ShaderRead"/> so the bands before it stay.
		/// </summary>
		public void WriteTextureRows( TextureHandle texture, ReadOnlySpan<byte> data, int mip, int layer, int y, int height, ImageLayout from )
		{
			var deferred = DeferredUploads();
			var list = deferred ?? BeginCommandList( QueueType.Graphics, "WriteTexture" );
			try
			{
				var info = InfoOf( texture );
				list.Barrier( new TextureBarrier
				{
					Texture = texture,
					OldLayout = from,
					NewLayout = ImageLayout.CopyDestination,
					SourceStage = PipelineStage.AllCommands,
					SourceAccess = MemoryAccess.MemoryWrite,
					DestinationStage = PipelineStage.Transfer,
					DestinationAccess = MemoryAccess.TransferWrite,
					BaseMip = mip,
					MipCount = 1,
					BaseLayer = layer,
					LayerCount = 1,
				} );

				list.UpdateTexture( texture, data, mip, layer, Math.Max( info.Width >> mip, 1 ), height, 0, y );
				list.Barrier( new TextureBarrier
				{
					Texture = texture,
					OldLayout = ImageLayout.CopyDestination,
					NewLayout = ImageLayout.ShaderRead,
					SourceStage = PipelineStage.Transfer,
					SourceAccess = MemoryAccess.TransferWrite,
					DestinationStage = PipelineStage.AllCommands,
					DestinationAccess = MemoryAccess.MemoryRead,
					BaseMip = mip,
					MipCount = 1,
					BaseLayer = layer,
					LayerCount = 1,
				} );
			}
			catch
			{
				if ( deferred is null ) list.Discard();
				throw;
			}

			if ( deferred is null ) SubmitAndRecycle( list );
			else Interlocked.Add( ref deferredBytes, data.Length );
		}

		/// <summary>
		/// Copy <paramref name="mips"/> mips of a 2D texture, every layer, from <paramref name="sourceMip"/> on into another's
		/// from <paramref name="destinationMip"/> on, on the GPU: a streamed texture's new image takes the mips its old one holds
		/// rather than having them read and written again. The source is in <paramref name="layout"/> and is left in it; the
		/// destination's mips go from undefined to <see cref="ImageLayout.ShaderRead"/>. Recorded with this thread's
		/// <see cref="DeferUploads"/> scope when it has one, or submitted and waited for. Same format and layers, and the mips'
		/// sizes must match. The bytes copied.
		/// </summary>
		public long CopyMips( TextureHandle source, ImageLayout layout, int sourceMip, TextureHandle destination, int destinationMip, int mips )
		{
			var from = InfoOf( source );
			var to = InfoOf( destination );
			if ( from.Dimension != TextureDimension.Texture2D || to.Dimension != TextureDimension.Texture2D || from.Format != to.Format || from.Layers != to.Layers || from.Samples > 1 ) throw new ArgumentException( $"{from.Name}'s mips can't be copied into {to.Name}: copies are between 2D textures of one format and layer count" );
			ArgumentOutOfRangeException.ThrowIfNegative( sourceMip );
			ArgumentOutOfRangeException.ThrowIfNegative( destinationMip );
			ArgumentOutOfRangeException.ThrowIfGreaterThan( sourceMip + mips, from.Mips, nameof( mips ) );
			ArgumentOutOfRangeException.ThrowIfGreaterThan( destinationMip + mips, to.Mips, nameof( mips ) );
			if ( Math.Max( from.Width >> sourceMip, 1 ) != Math.Max( to.Width >> destinationMip, 1 ) || Math.Max( from.Height >> sourceMip, 1 ) != Math.Max( to.Height >> destinationMip, 1 ) ) throw new ArgumentException( $"{from.Name} mip {sourceMip} isn't the size of {to.Name} mip {destinationMip}" );
			if ( mips <= 0 ) return 0;

			var layers = Get( source ).ArrayLayers;
			long bytes = 0;
			var deferred = DeferredUploads();
			var list = deferred ?? BeginCommandList( QueueType.Graphics, "CopyMips" );
			try
			{
				list.Barrier( new TextureBarrier { Texture = source, OldLayout = layout, NewLayout = ImageLayout.CopySource, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.MemoryWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead, BaseMip = sourceMip, MipCount = mips, LayerCount = layers } );
				list.Barrier( new TextureBarrier { Texture = destination, OldLayout = ImageLayout.Undefined, NewLayout = ImageLayout.CopyDestination, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.None, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferWrite, BaseMip = destinationMip, MipCount = mips, LayerCount = layers } );
				for ( int mip = 0; mip < mips; mip++ )
				{
					for ( int layer = 0; layer < layers; layer++ ) list.CopyTextureSubresource( source, sourceMip + mip, layer, destination, destinationMip + mip, layer );
					bytes += (long)from.Format.RowPitch( Math.Max( from.Width >> (sourceMip + mip), 1 ) ) * from.Format.Rows( Math.Max( from.Height >> (sourceMip + mip), 1 ) ) * layers;
				}

				list.Barrier( new TextureBarrier { Texture = source, OldLayout = ImageLayout.CopySource, NewLayout = layout, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferRead, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.MemoryRead, BaseMip = sourceMip, MipCount = mips, LayerCount = layers } );
				list.Barrier( new TextureBarrier { Texture = destination, OldLayout = ImageLayout.CopyDestination, NewLayout = ImageLayout.ShaderRead, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.MemoryRead, BaseMip = destinationMip, MipCount = mips, LayerCount = layers } );
			}
			catch
			{
				if ( deferred is null ) list.Discard();
				throw;
			}

			if ( deferred is null ) SubmitAndRecycle( list );
			return bytes;
		}

		/// <summary>
		/// Point the bindless table's vertex cache (binding 49) or pipeline texture indices (binding 60) at a storage buffer.
		/// Only while no submitted work reads them.
		/// </summary>
		public void SetBindlessBuffer( int binding, BufferHandle buffer )
		{
			if ( binding != ShaderAbi.BindlessVertexCache && binding != ShaderAbi.BindlessPipelineTextures ) throw new ArgumentException( $"Binding {binding} isn't a bindless buffer" );
			ref var record = ref Get( buffer );
			Bindless.SetBuffer( binding, record.Buffer, (ulong)record.Size );
			if ( binding == ShaderAbi.BindlessVertexCache ) vertexCacheBuffer = buffer;
			else pipelineTexturesBuffer = buffer;
		}

		BufferHandle vertexCacheBuffer, pipelineTexturesBuffer;

		/// <summary>
		/// A storage buffer's slot in the bindless raw buffer array (<c>g_bindless_VertexBuffers</c>, binding 63), added the
		/// first time it's asked for and freed with the buffer. Ask before recording work that reads it.
		/// </summary>
		public int BindlessIndex( BufferHandle buffer ) => TryBindlessIndex( buffer, out var slot ) ? slot : throw new GpuException( $"The bindless table is out of raw buffer slots ({BindlessTable.BufferCount})" );

		/// <summary>How many slots the bindless raw buffer array has.</summary>
		public int RawBufferSlots => BindlessTable.BufferCount;

		/// <summary>
		/// As <see cref="BindlessIndex(BufferHandle)"/>, or false when no more than <paramref name="reserve"/> slots of the raw
		/// buffer array are left: for buffers that can be read another way without one, leaving the rest to those that can't.
		/// </summary>
		public bool TryBindlessIndex( BufferHandle buffer, out int slot, int reserve = 0 )
		{
			ref var record = ref Get( buffer );
			slot = record.BindlessSlot - 1;
			if ( slot >= 0 ) return true;
			if ( (record.Usage & BufferUsage.Storage) == 0 ) throw new ArgumentException( $"{record.Name} isn't a storage buffer" );

			var gated = EnterGate();
			try
			{
				lock ( Bindless )
				{
					slot = record.BindlessSlot - 1;
					if ( slot >= 0 ) return true;
					if ( !Bindless.TryAddBuffer( record.Buffer, 0, (ulong)record.Size, out slot, reserve ) ) return false;
					record.BindlessSlot = slot + 1;
					return true;
				}
			}
			finally
			{
				if ( gated ) ExitGate();
			}
		}

		void DestroyFrames()
		{
			if ( frames is null ) return;

			foreach ( var f in frames )
			{
				foreach ( var list in f.Lists ) list.Destroy();
				f.Lists.Clear();
			}

			foreach ( var bag in freeLists )
			{
				while ( bag.TryTake( out var list ) ) list.Destroy();
			}

			foreach ( var pages in FreePages )
			{
				while ( pages.TryTake( out var page ) ) DestroyPage( page );
			}
		}
	}
}
