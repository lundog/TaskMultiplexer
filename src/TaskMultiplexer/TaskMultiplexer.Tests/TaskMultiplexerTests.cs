using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TaskMultiplexing.Tests
{
    [TestClass]
    public class TaskMultiplexerTests
    {
		[TestMethod]
		public void GetMultiplexed_SlowAsyncValueFactory_InvokesOnce()
		{
			var taskMultiplexer = new TaskMultiplexer<int, string>();
			int valueFactoryInvocationCount = 0;
			Func<int, Task<string>> valueFactory = async x =>
			{
				await Task.Delay(5000).ConfigureAwait(false);
				Interlocked.Increment(ref valueFactoryInvocationCount);
				return x.ToString();
			};

			ThreadHelpers.InvokeThreads(10, () => taskMultiplexer.GetMultiplexed(1, valueFactory).Wait());

			Assert.AreEqual(1, valueFactoryInvocationCount);
		}

		[TestMethod]
		public void GetMultiplexed_SlowSyncValueFactory_InvokesOnce()
		{
			var taskMultiplexer = new TaskMultiplexer<int, string>();
			int valueFactoryInvocationCount = 0;
			Func<int, Task<string>> valueFactory = x =>
			{
				Thread.Sleep(5000);
				Interlocked.Increment(ref valueFactoryInvocationCount);
				return Task.FromResult(x.ToString());
			};

			ThreadHelpers.InvokeThreads(10, () => taskMultiplexer.GetMultiplexed(1, valueFactory).Wait());

			Assert.AreEqual(1, valueFactoryInvocationCount);
		}

		[TestMethod]
		public void GetMultiplexedBatch_SlowAsyncValueFactory_FetchesEachKeyOnce()
		{
			var taskMultiplexer = new TaskMultiplexer<int, string>();
			var keyFetchCounts = new int[10];
			Func<ICollection<int>, Task<IDictionary<int, string>>> valueFactory = async keys =>
			{
				await Task.Delay(5000).ConfigureAwait(false);
				foreach (var key in keys)
				{
					Interlocked.Increment(ref keyFetchCounts[key]);
				}
				var values = keys
					.Distinct()
					.ToDictionary(k => k, k => k.ToString());
				return values;
			};

			int threadIndex = -1;
			ThreadHelpers.InvokeThreads(10, () =>
			{
				// *[0,5], *[1,6], *[2,7], *[3,8], *[4,9], [0,5], [1,6], [2,7], [3,8], [4,9]
				var key1 = Interlocked.Increment(ref threadIndex) % 5;
				var key2 = key1 + 5;
				var keys = new[] { key1, key2 };
				taskMultiplexer.GetMultiplexed(keys, valueFactory).Wait();
			});

			// The number of valueFactory invocations is not asserted. It is usually 5, but two threads requesting the
			// same pair can each register one of its keys, and then each fetches one key and joins the other's task.
			for (int key = 0; key < keyFetchCounts.Length; key++)
			{
				Assert.AreEqual(1, keyFetchCounts[key], "Fetch count for key " + key);
			}
		}

		[TestMethod]
		public async Task GetMultiplexedBatch_DuplicateKeys_PassesDistinctKeysToValueFactory()
		{
			var taskMultiplexer = new TaskMultiplexer<int, string>();
			ICollection<int> valueFactoryKeys = null;
			Func<ICollection<int>, Task<IDictionary<int, string>>> valueFactory = keys =>
			{
				valueFactoryKeys = keys.ToList();
				return Task.FromResult<IDictionary<int, string>>(keys.Distinct().ToDictionary(k => k, k => k.ToString()));
			};

			var values = await WithTimeout(taskMultiplexer.GetMultiplexed(new[] { 1, 1, 2, 1 }, valueFactory));

			Assert.IsTrue(new[] { 1, 2 }.SequenceEqual(valueFactoryKeys), "Keys passed to valueFactory: " + string.Join(",", valueFactoryKeys));
			Assert.AreEqual(2, values.Count);
			Assert.AreEqual("1", values[1]);
			Assert.AreEqual("2", values[2]);
		}

		[TestMethod]
		public async Task GetMultiplexedBatch_NullKey_ThrowsAndReleasesOtherKeys()
		{
			var taskMultiplexer = new TaskMultiplexer<string, string>();
			Func<ICollection<string>, Task<IDictionary<string, string>>> valueFactory = keys =>
				Task.FromResult<IDictionary<string, string>>(keys.ToDictionary(k => k, k => k));

			await Assert.ThrowsExceptionAsync<ArgumentNullException>(() => taskMultiplexer.GetMultiplexed(new[] { "a", null }, valueFactory));

			// "a" was registered before the null key threw. It must not stay mapped to a task that never runs.
			var value = await WithTimeout(taskMultiplexer.GetMultiplexed("a", key => Task.FromResult(key)));

			Assert.AreEqual("a", value);
		}

		[TestMethod]
		public async Task GetMultiplexedBatch_ValueFactoryMutatesKeys_ReleasesKeys()
		{
			var taskMultiplexer = new TaskMultiplexer<int, string>();
			int valueFactoryInvocationCount = 0;
			Func<ICollection<int>, Task<IDictionary<int, string>>> valueFactory = keys =>
			{
				Interlocked.Increment(ref valueFactoryInvocationCount);
				IDictionary<int, string> values = keys.ToDictionary(k => k, k => k.ToString());
				keys.Clear();
				return Task.FromResult(values);
			};

			await WithTimeout(taskMultiplexer.GetMultiplexed(new[] { 1, 2 }, valueFactory));
			await WithTimeout(taskMultiplexer.GetMultiplexed(new[] { 1, 2 }, valueFactory));

			// The first task is complete, so the second call must not be served by it.
			Assert.AreEqual(2, valueFactoryInvocationCount);
		}

		[TestMethod]
		public async Task GetMultiplexedBatch_ValueFactoryReturnsNull_ReturnsEmpty()
		{
			var taskMultiplexer = new TaskMultiplexer<int, string>();
			Func<ICollection<int>, Task<IDictionary<int, string>>> valueFactory = keys =>
				Task.FromResult<IDictionary<int, string>>(null);

			var values = await WithTimeout(taskMultiplexer.GetMultiplexed(new[] { 1, 2 }, valueFactory));

			Assert.IsNotNull(values);
			Assert.AreEqual(0, values.Count);
		}

		[TestMethod]
		public async Task GetMultiplexed_NullValueFactory_ThrowsArgumentNullException()
		{
			var taskMultiplexer = new TaskMultiplexer<int, string>();

			await Assert.ThrowsExceptionAsync<ArgumentNullException>(() => taskMultiplexer.GetMultiplexed(1, null));
			await Assert.ThrowsExceptionAsync<ArgumentNullException>(() => taskMultiplexer.GetMultiplexed(new[] { 1 }, null));
			await Assert.ThrowsExceptionAsync<ArgumentNullException>(() => taskMultiplexer.GetMultiplexed(null, keys => Task.FromResult<IDictionary<int, string>>(null)));
		}

		[TestMethod]
		public void GetMultiplexedBatch_JoinedWhileRegisteringKeys_InvokesValueFactoryOffCallerThread()
		{
			// A request can only join if it arrives while the batch caller is between registering its first key and
			// starting the fetch, so retry in the rare case that the timing doesn't line up.
			for (int attempt = 0; attempt < 5; attempt++)
			{
				if (TryJoinBatchWhileRegisteringKeys(out var callerThreadId, out var valueFactoryThreadId))
				{
					Assert.AreNotEqual(callerThreadId, valueFactoryThreadId, "valueFactory ran inline on the thread that called GetMultiplexed.");
					return;
				}
			}

			Assert.Inconclusive("No request joined the batch task while its keys were being registered.");
		}

		private static bool TryJoinBatchWhileRegisteringKeys(out int callerThreadId, out int valueFactoryThreadId)
		{
			var taskMultiplexer = new TaskMultiplexer<object, string>();
			var firstKey = new object();
			// Hashing this key is slow, which holds the batch caller between registering firstKey and starting the fetch.
			var slowKey = new SlowHashKey(200);
			int batchCallerThreadId = 0;
			int batchValueFactoryThreadId = 0;
			Func<ICollection<object>, Task<IDictionary<object, string>>> valueFactory = keys =>
			{
				batchValueFactoryThreadId = Thread.CurrentThread.ManagedThreadId;
				return Task.FromResult<IDictionary<object, string>>(keys.ToDictionary(k => k, k => "batch"));
			};

			var caller = new Thread(() =>
			{
				batchCallerThreadId = Thread.CurrentThread.ManagedThreadId;
				taskMultiplexer.GetMultiplexed(new[] { firstKey, slowKey }, valueFactory).Wait();
			});
			caller.Start();

			// Keep asking for firstKey until a request joins the batch caller's task instead of running its own fetch.
			string joinedValue = null;
			while (joinedValue != "batch" && caller.IsAlive)
			{
				Thread.Sleep(1);
				joinedValue = taskMultiplexer.GetMultiplexed(firstKey, key => Task.FromResult("single")).Result;
			}
			caller.Join();

			callerThreadId = batchCallerThreadId;
			valueFactoryThreadId = batchValueFactoryThreadId;
			return joinedValue == "batch";
		}

		private static async Task<TResult> WithTimeout<TResult>(Task<TResult> task)
		{
			if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10))) != task)
			{
				Assert.Fail("The task did not complete within 10 seconds.");
			}
			return await task;
		}

		private sealed class SlowHashKey
		{
			private readonly int _millisecondsDelay;

			public SlowHashKey(int millisecondsDelay)
			{
				_millisecondsDelay = millisecondsDelay;
			}

			public override int GetHashCode()
			{
				Thread.Sleep(_millisecondsDelay);
				return base.GetHashCode();
			}
		}
	}
}
