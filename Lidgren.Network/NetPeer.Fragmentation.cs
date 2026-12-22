using System;
using System.Threading;
using System.Collections.Generic;

namespace Lidgren.Network
{
	public partial class NetPeer
	{
		private int m_lastUsedFragmentGroup;

		// on user thread
		private NetSendResult SendFragmentedMessage(NetOutgoingMessage msg, IList<NetConnection> recipients, NetDeliveryMethod method, int sequenceChannel)
		{
			// Note: this group id is PER SENDING/NetPeer; ie. same id is sent to all recipients;
			// this should be ok however; as long as recipients differentiate between same id but different sender
			int group = Interlocked.Increment(ref m_lastUsedFragmentGroup);
			if (group >= NetConstants.MaxFragmentationGroups)
			{
				// @TODO: not thread safe; but in practice probably not an issue
				m_lastUsedFragmentGroup = 1;
				group = 1;
			}
			msg.m_fragmentGroup = group;

			// do not send msg; but set fragmentgroup in case user tries to recycle it immediately

			// create fragmentation specifics
			int totalBytes = msg.LengthBytes;

			// determine minimum mtu for all recipients
			int mtu = GetMTU(recipients);
			int bytesPerChunk = NetFragmentationHelper.GetBestChunkSize(group, totalBytes, mtu);

			int numChunks = totalBytes / bytesPerChunk;
			if (numChunks * bytesPerChunk < totalBytes)
				numChunks++;

			NetSendResult retval = NetSendResult.Sent;

			// Drop the whole message for recipients whose send window can't take every fragment. Sending only some
			// fragments of an unreliable message wastes bandwidth on a message that can never be reassembled.
			for (int i = 0; i < recipients.Count; i++)
			{
				if (recipients[i].CanEnqueueFragments(method, sequenceChannel, numChunks))
					continue;

				var fitting = new List<NetConnection>(recipients.Count);
				foreach (NetConnection recipient in recipients)
				{
					if (recipient.CanEnqueueFragments(method, sequenceChannel, numChunks))
					{
						fitting.Add(recipient);
						continue;
					}

					for (int c = 0; c < numChunks; c++)
						recipient.m_statistics.MessageDropped();
				}

				retval = NetSendResult.Dropped;
				if (fitting.Count == 0)
					return retval;

				recipients = fitting;
				break;
			}

			int bitsPerChunk = bytesPerChunk * 8;
			int bitsLeft = msg.LengthBits;
			for (int i = 0; i < numChunks; i++)
			{
				NetOutgoingMessage chunk = CreateMessage(0);

				chunk.m_bitLength = (bitsLeft > bitsPerChunk ? bitsPerChunk : bitsLeft);
				chunk.m_data = msg.m_data;
				chunk.m_fragmentGroup = group;
				chunk.m_fragmentGroupTotalBits = totalBytes * 8;
				chunk.m_fragmentChunkByteSize = bytesPerChunk;
				chunk.m_fragmentChunkNumber = i;

				NetException.Assert(chunk.m_bitLength != 0);
				NetException.Assert(chunk.GetEncodedSize() < mtu);

				Interlocked.Add(ref chunk.m_recyclingCount, recipients.Count);

				foreach (NetConnection recipient in recipients)
				{
					var res = recipient.EnqueueMessage(chunk, method, sequenceChannel);
					if (res == NetSendResult.Dropped)
						Interlocked.Decrement(ref chunk.m_recyclingCount);
					if ((int)res > (int)retval)
						retval = res; // return "worst" result
				}

				bitsLeft -= bitsPerChunk;
			}

			return retval;
		}

		private void HandleReleasedFragment(NetIncomingMessage im)
		{
			VerifyNetworkThread();

			//
			// read fragmentation header and combine fragments
			//
			if (!NetFragmentationHelper.TryReadHeader(
				im.Data, 0, im.LengthBytes,
				out int ptr,
				out int group,
				out int totalBits,
				out int chunkByteSize,
				out int chunkNumber
			))
			{
				LogRateLimitedWarning(NetLogRateLimitTarget.MalformedFragment, im.SenderEndPoint, $"Dropping malformed fragment header from {im.SenderEndPoint}");
				Recycle(im);
				return;
			}

			NetException.Assert(im.LengthBytes > ptr);

			NetException.Assert(group > 0);
			NetException.Assert(totalBits > 0);
			NetException.Assert(chunkByteSize > 0);

			int totalBytes = NetUtility.BytesToHoldBits(totalBits);
			int payloadLength = im.LengthBytes - ptr;

			if (im.SenderConnection == null
				|| group <= 0
				|| totalBits <= 0
				|| chunkByteSize <= 0
				|| chunkByteSize > NetConstants.MaximumFragmentChunkSize
				|| totalBytes <= 0
				|| totalBytes > NetConstants.MaximumFragmentGroupSize
				|| payloadLength <= 0
				|| payloadLength > chunkByteSize)
			{
				LogRateLimitedWarning(NetLogRateLimitTarget.MalformedFragment, im.SenderEndPoint, $"Dropping malformed fragment from {im.SenderEndPoint} (group={group}, totalBits={totalBits}, chunkByteSize={chunkByteSize}, payload={payloadLength})");
				Recycle(im);
				return;
			}

			int totalNumChunks = (totalBytes + chunkByteSize - 1) / chunkByteSize;

			NetException.Assert(chunkNumber < totalNumChunks);

			// Every chunk but the last must be exactly chunkByteSize and the last must
			// be exactly the remainder. Otherwise tiny chunks could "complete" a large
			// group with little traffic, exposing stale pooled buffer contents.
			int expectedPayload = chunkNumber == totalNumChunks - 1
				? totalBytes - (totalNumChunks - 1) * chunkByteSize
				: chunkByteSize;

			if (chunkNumber < 0
				|| chunkNumber >= totalNumChunks
				|| payloadLength != expectedPayload)
			{
				LogRateLimitedWarning(NetLogRateLimitTarget.MalformedFragment, im.SenderEndPoint, $"Dropping out-of-range fragment {chunkNumber}/{totalNumChunks} from {im.SenderEndPoint}");
				Recycle(im);
				return;
			}

			NetException.Assert(im.SenderConnection != null);

			var groups = im.SenderConnection.m_receivedFragmentGroups;
			double now = NetTime.Now;
			ExpireFragmentGroups(groups, now);
			bool reliable = im.DeliveryMethod >= NetDeliveryMethod.ReliableUnordered;
			if (!groups.TryGetValue(group, out var info))
			{
				// A lost unreliable fragment is never resent so its group would otherwise sit here until it expires.
				// On a lossy connection that fills the group limit and drops every later fragmented message.
				if (!reliable)
				{
					EvictOldestUnreliableFragmentGroups(groups,
						NetConstants.MaximumConcurrentUnreliableFragmentGroups - 1);
				}

				// single fragment groups can't accumulate unbounded buffers
				if (groups.Count >= NetConstants.MaximumConcurrentFragmentGroups)
				{
					LogRateLimitedWarning(NetLogRateLimitTarget.MalformedFragment, im.SenderEndPoint, $"Too many concurrent fragment groups from {im.SenderEndPoint}; dropping fragment");
					Recycle(im);
					return;
				}

				if (GetTotalFragmentGroupBytes(groups) + totalBytes > m_configuration.m_maximumFragmentReassemblyBytesPerConnection)
				{
					LogRateLimitedWarning(NetLogRateLimitTarget.MalformedFragment, im.SenderEndPoint, $"Too much fragment reassembly data from {im.SenderEndPoint}; dropping fragment");
					Recycle(im);
					return;
				}

				info = new ReceivedFragmentGroup(
					GetStorage(totalBytes),
					new NetBitVector(totalNumChunks),
					totalBytes,
					totalBits,
					chunkByteSize,
					totalNumChunks,
					now,
					reliable);
				groups[group] = info;
			}
			// The computed offset/copy and received chunk bit vector depend on this
			// header data matching the first fragment for the group.
			else if (info.TotalBytes != totalBytes
				|| info.TotalBits != totalBits
				|| info.ChunkByteSize != chunkByteSize
				|| info.TotalNumChunks != totalNumChunks
				|| info.Reliable != reliable)
			{
				LogRateLimitedWarning(NetLogRateLimitTarget.MalformedFragment, im.SenderEndPoint, $"Dropping inconsistent fragment for group {group} from {im.SenderEndPoint}");
				Recycle(im);
				return;
			}

			if (!info.MarkChunkReceived(chunkNumber))
			{
				Recycle(im);
				return;
			}

			info.LastReceived = now;

			// copy to data
			int offset = (chunkNumber * chunkByteSize);
			Buffer.BlockCopy(im.Data, ptr, info.Data, offset, payloadLength);

			int cnt = info.ReceivedChunkCount;
			//LogVerbose($"Found fragment #{chunkNumber} in group {group} offset {offset} of total bits {totalBits} (total chunks done {cnt})");

			LogVerbose($"Received fragment {chunkNumber} of {totalNumChunks} ({cnt} chunks received)");

			if (cnt == totalNumChunks)
			{
				// Done! Transform this incoming message
				im.m_data = info.Data;
				im.m_bitLength = totalBits;
				im.m_isFragment = false;

				LogVerbose($"Fragment group #{group} fully received in {totalNumChunks} chunks ({totalBits} bits)");
				groups.Remove(group);

				ReleaseMessage(im);
			}
			else
			{
				// data has been copied; recycle this incoming message
				Recycle(im);
			}

			return;
		}

		internal void ExpireFragmentGroups(Dictionary<int, ReceivedFragmentGroup> groups, double now)
		{
			if (groups.Count == 0)
				return;

			double oldestAllowed = now - m_configuration.m_fragmentGroupTimeout;
			foreach (var pair in new List<KeyValuePair<int, ReceivedFragmentGroup>>(groups))
			{
				if (pair.Value.LastReceived >= oldestAllowed)
					continue;

				Recycle(pair.Value.Data);
				groups.Remove(pair.Key);
			}
		}

		/// <summary>
		/// Dumps any unreliable received fragments above the keep cap.
		/// </summary>
		private void EvictOldestUnreliableFragmentGroups(Dictionary<int, ReceivedFragmentGroup> groups, int keep)
		{
			while (true)
			{
				int count = 0;
				int oldestKey = 0;
				ReceivedFragmentGroup? oldest = null;
				foreach (var pair in groups)
				{
					if (pair.Value.Reliable)
						continue;

					count++;
					if (oldest == null || pair.Value.LastReceived < oldest.LastReceived)
					{
						oldest = pair.Value;
						oldestKey = pair.Key;
					}
				}

				if (count <= keep || oldest == null)
					return;

				Recycle(oldest.Data);
				groups.Remove(oldestKey);
			}
		}

		private static int GetTotalFragmentGroupBytes(Dictionary<int, ReceivedFragmentGroup> groups)
		{
			int total = 0;
			foreach (var group in groups.Values)
				total += group.TotalBytes;
			return total;
		}
	}
}
