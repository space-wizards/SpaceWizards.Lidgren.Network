namespace Lidgren.Network;

public partial class NetPeer
{
	internal sealed class ReceivedFragmentGroup
	{
		public byte[] Data { get; }
		public NetBitVector ReceivedChunks { get; }
		public int TotalBytes { get; }
		public int TotalBits { get; }
		public int ChunkByteSize { get; }
		public int TotalNumChunks { get; }
		public double LastReceived { get; set; }
		public int ReceivedChunkCount { get; private set; }

		/// <summary>
		/// Whether the group's fragments were sent reliably.
		/// </summary>
		public bool Reliable { get; }

		public ReceivedFragmentGroup(byte[] data, NetBitVector receivedChunks, int totalBytes, int totalBits, int chunkByteSize, int totalNumChunks, double lastReceived, bool reliable)
		{
			Reliable = reliable;
			Data = data;
			ReceivedChunks = receivedChunks;
			TotalBytes = totalBytes;
			TotalBits = totalBits;
			ChunkByteSize = chunkByteSize;
			TotalNumChunks = totalNumChunks;
			LastReceived = lastReceived;
		}

		/// <returns>True if the chunk was not previously marked</returns>
		public bool MarkChunkReceived(int chunkNumber)
		{
			if (ReceivedChunks[chunkNumber])
				return false;

			ReceivedChunks[chunkNumber] = true;
			ReceivedChunkCount++;
			return true;
		}
	}
}
