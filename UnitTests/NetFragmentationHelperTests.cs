using Lidgren.Network;
using NUnit.Framework;
using System;
using System.Net;
using System.Reflection;
using System.Threading;

namespace UnitTests;

[TestFixture]
[TestOf(typeof(NetFragmentationHelper))]
public sealed class NetFragmentationHelperTests
{
	[Test]
	public void TryReadHeaderReadsValidHeader()
	{
		var buffer = new byte[32];
		var end = NetFragmentationHelper.WriteHeader(buffer, 0, 7, 4096, 512, 3);

		var ok = TryReadHeader(
			buffer, 0, end,
			out var headerEnd,
			out var group,
			out var totalBits,
			out var chunkByteSize,
			out var chunkNumber);

		Assert.Multiple(() =>
		{
			Assert.That(ok, Is.True);
			Assert.That(headerEnd, Is.EqualTo(end));
			Assert.That(group, Is.EqualTo(7));
			Assert.That(totalBits, Is.EqualTo(4096));
			Assert.That(chunkByteSize, Is.EqualTo(512));
			Assert.That(chunkNumber, Is.EqualTo(3));
		});
	}

	[Test]
	public void TryReadHeaderRejectsTruncatedVarint()
	{
		var buffer = new byte[] { 1, 0x80 };

		var ok = TryReadHeader(
			buffer, 0, buffer.Length,
			out _,
			out _,
			out _,
			out _,
			out _);

		Assert.That(ok, Is.False);
	}

	[Test]
	public void TryReadHeaderRejectsTooLong()
	{
		var buffer = new byte[] { 0x80, 0x80, 0x80, 0x80, 0x80 };

		var ok = TryReadHeader(
			buffer, 0, buffer.Length,
			out _,
			out _,
			out _,
			out _,
			out _);

		Assert.That(ok, Is.False);
	}

	[Test]
	public void TryReadHeaderRejectsIntOverflow()
	{
		var buffer = new byte[] { 0xff, 0xff, 0xff, 0xff, 0x7f };

		var ok = TryReadHeader(
			buffer, 0, buffer.Length,
			out _,
			out _,
			out _,
			out _,
			out _);

		Assert.That(ok, Is.False);
	}

	[Test]
	public void TryReadHeaderDoesNotReadPastLogicalEnd()
	{
		var buffer = new byte[] { 1, 0x80, 0, 1, 0 };

		var ok = TryReadHeader(
			buffer, 0, 2,
			out _,
			out _,
			out _,
			out _,
			out _);

		Assert.That(ok, Is.False);
	}

	[Test]
	public void ReassemblyDropsNewFragmentGroupWhenByteLimitWouldBeExceeded()
	{
		var peer = CreatePeer(nameof(ReassemblyDropsNewFragmentGroupWhenByteLimitWouldBeExceeded));
		peer.Configuration.MaximumFragmentReassemblyBytesPerConnection = 30;
		var connection = CreateConnection(peer);

		peer.ReleaseMessage(CreateFragment(connection, group: 1, totalBytes: 20, chunkByteSize: 10, chunkNumber: 0, payloadBytes: 10));
		peer.ReleaseMessage(CreateFragment(connection, group: 2, totalBytes: 20, chunkByteSize: 10, chunkNumber: 0, payloadBytes: 10));

		Assert.Multiple(() =>
		{
			Assert.That(connection.m_receivedFragmentGroups.ContainsKey(1), Is.True);
			Assert.That(connection.m_receivedFragmentGroups.ContainsKey(2), Is.False);
		});
	}

	[Test]
	public void ReassemblyExpiresOldFragmentGroupsBeforeCheckingByteLimit()
	{
		double originalNow = NetTime.Now;
		try
		{
			var peer = CreatePeer(nameof(ReassemblyExpiresOldFragmentGroupsBeforeCheckingByteLimit));
			peer.Configuration.MaximumFragmentReassemblyBytesPerConnection = 30;
			peer.Configuration.FragmentGroupTimeout = 0.1f;
			var connection = CreateConnection(peer);

			peer.ReleaseMessage(CreateFragment(connection, group: 1, totalBytes: 20, chunkByteSize: 10, chunkNumber: 0, payloadBytes: 10));

			double advancedNow = originalNow + 1.0;
			NetTime.SetNow(advancedNow);

			peer.ReleaseMessage(CreateFragment(connection, group: 2, totalBytes: 20, chunkByteSize: 10, chunkNumber: 0, payloadBytes: 10));

			Assert.Multiple(() =>
			{
				Assert.That(connection.m_receivedFragmentGroups.ContainsKey(1), Is.False);
				Assert.That(connection.m_receivedFragmentGroups.ContainsKey(2), Is.True);
			});
		}
		finally
		{
			NetTime.SetNow(originalNow);
		}
	}

	[Test]
	public void ReassemblyDropsShortChunks()
	{
		var peer = CreatePeer(nameof(ReassemblyDropsShortChunks));
		var connection = CreateConnection(peer);

		peer.ReleaseMessage(CreateFragment(connection, group: 1, totalBytes: 20, chunkByteSize: 10, chunkNumber: 0, payloadBytes: 5));

		Assert.That(connection.m_receivedFragmentGroups.ContainsKey(1), Is.False);
	}

	[Test]
	public void UnreliableFragmentLossDoesNotBlockLaterMessages()
	{
		var peer = CreatePeer(nameof(UnreliableFragmentLossDoesNotBlockLaterMessages));
		var connection = CreateConnection(peer);

		// Many unreliable messages losing their second fragment, more than the concurrent group limit.
		for (int group = 1; group <= NetConstants.MaximumConcurrentFragmentGroups * 2; group++)
		{
			peer.ReleaseMessage(CreateFragment(connection, group, totalBytes: 20, chunkByteSize: 10, chunkNumber: 0,
				payloadBytes: 10, NetMessageType.UserUnreliable));
		}

		// A later unreliable message that arrives whole must still be reassembled.
		const int lastGroup = 1000;
		peer.ReleaseMessage(CreateFragment(connection, lastGroup, totalBytes: 20, chunkByteSize: 10, chunkNumber: 0, payloadBytes: 10, NetMessageType.UserUnreliable));
		peer.ReleaseMessage(CreateFragment(connection, lastGroup, totalBytes: 20, chunkByteSize: 10, chunkNumber: 1, payloadBytes: 10, NetMessageType.UserUnreliable));

		var released = ReadDataMessage(peer);
		
		Assert.Multiple(() =>
		{
			Assert.That(released, Is.Not.Null, "the complete message was dropped");
			Assert.That(released?.LengthBytes, Is.EqualTo(20));
			Assert.That(connection.m_receivedFragmentGroups.Count, Is.LessThanOrEqualTo(NetConstants.MaximumConcurrentUnreliableFragmentGroups));
		});
	}

	[Test]
	public void UnreliableFragmentGroupsEvictOldestFirst()
	{
		// Sanity check we're not dumping newest ones.
		double originalNow = NetTime.Now;
		try
		{
			var peer = CreatePeer(nameof(UnreliableFragmentGroupsEvictOldestFirst));
			var connection = CreateConnection(peer);

			int count = NetConstants.MaximumConcurrentUnreliableFragmentGroups + 1;
			for (int group = 1; group <= count; group++)
			{
				NetTime.SetNow(originalNow + group);
				peer.ReleaseMessage(CreateFragment(connection, group, totalBytes: 20, chunkByteSize: 10, chunkNumber: 0, payloadBytes: 10, NetMessageType.UserUnreliable));
			}

			Assert.Multiple(() =>
			{
				Assert.That(connection.m_receivedFragmentGroups.ContainsKey(1), Is.False);
				for (int group = 2; group <= count; group++)
					Assert.That(connection.m_receivedFragmentGroups.ContainsKey(group), Is.True);
			});
		}
		finally
		{
			NetTime.SetNow(originalNow);
		}
	}

	[Test]
	public void ReliableFragmentGroupsAreNotEvictedByUnreliableOnes()
	{
		var peer = CreatePeer(nameof(ReliableFragmentGroupsAreNotEvictedByUnreliableOnes));
		var connection = CreateConnection(peer);

		const int reliableGroups = 4;
		
		for (int group = 1; group <= reliableGroups; group++)
		{
			peer.ReleaseMessage(CreateFragment(connection, group, totalBytes: 20, chunkByteSize: 10, chunkNumber: 0,
				payloadBytes: 10, NetMessageType.UserReliableUnordered));
		}

		for (int group = 100; group < 100 + NetConstants.MaximumConcurrentUnreliableFragmentGroups * 4; group++)
		{
			peer.ReleaseMessage(CreateFragment(connection, group, totalBytes: 20, chunkByteSize: 10, chunkNumber: 0,
				payloadBytes: 10, NetMessageType.UserUnreliable));
		}

		Assert.Multiple(() =>
		{
			for (int group = 1; group <= reliableGroups; group++)
			{
				Assert.That(connection.m_receivedFragmentGroups.ContainsKey(group), Is.True);
			}
			
			Assert.That(connection.m_receivedFragmentGroups.Count, Is.EqualTo(reliableGroups + NetConstants.MaximumConcurrentUnreliableFragmentGroups));
		});
	}

	private static NetIncomingMessage? ReadDataMessage(NetPeer peer)
	{
		// Warnings about dropped fragments are queued as messages too.
		while (peer.ReadMessage() is { } msg)
		{
			if (msg.MessageType == NetIncomingMessageType.Data)
				return msg;
		}

		return null;
	}

	// Blursed code to read the actual private method without just copying the underlying code and not accounting for
	// new changes.
	private static bool TryReadHeader(
		byte[] buffer,
		int ptr,
		int endPtr,
		out int headerEnd,
		out int group,
		out int totalBits,
		out int chunkByteSize,
		out int chunkNumber)
	{

		var method = typeof(NetFragmentationHelper).GetMethod(
			"TryReadHeader",
			BindingFlags.Static | BindingFlags.NonPublic);

		Assert.That(method, Is.Not.Null, "NetFragmentationHelper.TryReadHeader is missing.");

		object?[] args = { buffer, ptr, endPtr, 0, 0, 0, 0, 0 };
		var ok = (bool)method!.Invoke(null, args)!;

		headerEnd = (int)args[3]!;
		group = (int)args[4]!;
		totalBits = (int)args[5]!;
		chunkByteSize = (int)args[6]!;
		chunkNumber = (int)args[7]!;
		return ok;
	}

	private static NetPeer CreatePeer(string appIdentifier)
	{
		var peer = new NetPeer(new NetPeerConfiguration(appIdentifier));
		var networkThreadField = typeof(NetPeer).GetField("m_networkThread", BindingFlags.Instance | BindingFlags.NonPublic);
		Assert.That(networkThreadField, Is.Not.Null);
		networkThreadField!.SetValue(peer, Thread.CurrentThread);
		return peer;
	}

	private static NetConnection CreateConnection(NetPeer peer)
	{
		return new NetConnection(peer, new IPEndPoint(IPAddress.Loopback, 12345));
	}

	private static NetIncomingMessage CreateFragment(
		NetConnection connection,
		int group,
		int totalBytes,
		int chunkByteSize,
		int chunkNumber,
		int payloadBytes,
		NetMessageType messageType = NetMessageType.UserReliableUnordered)
	{
		var buffer = new byte[32 + payloadBytes];
		int ptr = NetFragmentationHelper.WriteHeader(buffer, 0, group, totalBytes * 8, chunkByteSize, chunkNumber);
		for (int i = 0; i < payloadBytes; i++)
			buffer[ptr + i] = (byte)(i + 1);

		return new NetIncomingMessage(NetIncomingMessageType.Data)
		{
			m_data = buffer,
			m_bitLength = (ptr + payloadBytes) * 8,
			m_isFragment = true,
			m_receivedMessageType = messageType,
			m_senderConnection = connection,
			m_senderEndPoint = connection.RemoteEndPoint
		};
	}
}
