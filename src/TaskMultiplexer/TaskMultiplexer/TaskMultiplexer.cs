using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace TaskMultiplexing
{
	/// <summary>
	/// Shares one in-flight <see cref="Task"/> per key, so that concurrent requests for the same key
	/// result in a single invocation of the value factory. Instances are thread-safe.
	/// </summary>
	/// <remarks>
	/// A request that joins an in-flight task receives the result of the value factory that started the task,
	/// including any exception it throws. Keys are released as soon as their task completes, so results are not cached.
	/// </remarks>
	public class TaskMultiplexer<TKey, T>
	{
		private ConcurrentDictionary<TKey, Lazy<Task<IDictionary<TKey, T>>>> Tasks { get; } = new ConcurrentDictionary<TKey, Lazy<Task<IDictionary<TKey, T>>>>();

		/// <summary>
		/// Gets the value for <paramref name="key"/>, joining the in-flight task for that key if there is one.
		/// </summary>
		/// <returns>
		/// The value, or <c>default</c> if the request joined a batch task whose value factory did not return the key.
		/// </returns>
		public async Task<T> GetMultiplexed(TKey key, Func<TKey, Task<T>> valueFactory)
		{
			if (valueFactory == null)
			{
				throw new ArgumentNullException(nameof(valueFactory));
			}

			var valuesTask = Tasks.GetOrAdd(key, k => CreateLazyValuesTask(k, valueFactory));
			var values = await valuesTask.Value.ConfigureAwait(false);
			values.TryGetValue(key, out var value);
			return value;
		}

		/// <summary>
		/// Gets the values for <paramref name="keys"/>. Keys with an in-flight task join it, and
		/// <paramref name="valueFactory"/> is invoked at most once, on a thread pool thread, with the remaining distinct keys.
		/// </summary>
		/// <returns>
		/// The values that were found. Keys that the value factories did not return are omitted.
		/// </returns>
		public async Task<IDictionary<TKey, T>> GetMultiplexed(IEnumerable<TKey> keys, Func<ICollection<TKey>, Task<IDictionary<TKey, T>>> valueFactory)
		{
			if (keys == null)
			{
				throw new ArgumentNullException(nameof(keys));
			}
			if (valueFactory == null)
			{
				throw new ArgumentNullException(nameof(valueFactory));
			}

			var keysList = keys.Distinct().ToList();
			var values = new Dictionary<TKey, T>(keysList.Count);

			if (keysList.Any())
			{
				// Another request can start the task before its keys are set. RunContinuationsAsynchronously keeps
				// SetResult from resuming that task inline on this thread, so valueFactory never runs on the caller's
				// thread or captures its SynchronizationContext.
				var newKeysTaskCompletionSource = new TaskCompletionSource<ICollection<TKey>>(TaskCreationOptions.RunContinuationsAsynchronously);
				var newValuesTask = CreateLazyValuesTask(newKeysTaskCompletionSource, valueFactory);

				List<TKey> newKeys = null;
				IDictionary<TKey, Lazy<Task<IDictionary<TKey, T>>>> existingValuesTasks = null;

				try
				{
					foreach (var key in keysList)
					{
						var valuesTask = Tasks.GetOrAdd(key, newValuesTask);
						if (ReferenceEquals(valuesTask, newValuesTask))
						{
							if (newKeys == null)
							{
								newKeys = new List<TKey>();
							}
							newKeys.Add(key);
						}
						else
						{
							if (existingValuesTasks == null)
							{
								existingValuesTasks = new Dictionary<TKey, Lazy<Task<IDictionary<TKey, T>>>>();
							}
							existingValuesTasks[key] = valuesTask;
						}
					}
				}
				catch (Exception ex)
				{
					// A key could not be registered (a null key, for example). The keys registered so far are mapped to
					// a task that is still waiting for its keys, so release them and fail that task for any request
					// that has already joined it. Otherwise those keys would never complete.
					if (newKeys != null)
					{
						Remove(newKeys);
					}
					newKeysTaskCompletionSource.SetException(ex);
					// Mark the exception as observed in case no request joined.
					_ = newKeysTaskCompletionSource.Task.Exception;
					throw;
				}

				if (newKeys != null)
				{
					newKeysTaskCompletionSource.SetResult(newKeys);
					var newValues = await newValuesTask.Value.ConfigureAwait(false);
					foreach (var valuePair in newValues)
					{
						values[valuePair.Key] = valuePair.Value;
					}
				}

				if (existingValuesTasks != null)
				{
					foreach (var valuesTaskPair in existingValuesTasks)
					{
						if ((await valuesTaskPair.Value.Value.ConfigureAwait(false)).TryGetValue(valuesTaskPair.Key, out var value))
						{
							values[valuesTaskPair.Key] = value;
						}
					}
				}
			}

			return values;
		}

		private Lazy<Task<IDictionary<TKey, T>>> CreateLazyValuesTask(TKey key, Func<TKey, Task<T>> valueFactory)
		{
			return new Lazy<Task<IDictionary<TKey, T>>>(() => Task.Run(async () =>
			{
				try
				{
					var value = await valueFactory(key).ConfigureAwait(false);
					return (IDictionary<TKey, T>)new Dictionary<TKey, T>
					{
						[key] = value
					};
				}
				finally
				{
					Remove(key);
				}
			}));
		}

		private Lazy<Task<IDictionary<TKey, T>>> CreateLazyValuesTask(TaskCompletionSource<ICollection<TKey>> keysTaskCompletionSource, Func<ICollection<TKey>, Task<IDictionary<TKey, T>>> valueFactory)
		{
			return new Lazy<Task<IDictionary<TKey, T>>>(() => Task.Run(async () =>
			{
				var keys = await keysTaskCompletionSource.Task.ConfigureAwait(false);
				// Release the keys that were registered, even if valueFactory modifies the collection it is given.
				var registeredKeys = keys.ToArray();

				try
				{
					var values = await valueFactory(keys).ConfigureAwait(false);
					return values ?? new Dictionary<TKey, T>();
				}
				finally
				{
					Remove(registeredKeys);
				}
			}));
		}

		private void Remove(TKey key)
		{
			Tasks.TryRemove(key, out var _);
		}

		private void Remove(IEnumerable<TKey> keys)
		{
			foreach (var key in keys)
			{
				Remove(key);
			}
		}
	}
}
