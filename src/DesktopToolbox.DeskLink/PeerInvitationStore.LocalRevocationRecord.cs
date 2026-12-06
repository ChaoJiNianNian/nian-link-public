#if PEER_LOCAL_REVOCATION_RESEARCH || PEER_LOCAL_REVOCATION_PRODUCT
using System.Security.Cryptography;

namespace DesktopToolbox.DeskLink;

public sealed partial class PeerInvitationStore
{
    // Pure value only: no persistence, permission, deletion or recovery is implemented here.
    // A future writer must revalidate the review under the same store gate before use.
    internal sealed record LocalRevocationRecord(Guid TransactionId, Guid SessionId, Guid OfferNonce, Guid StageId,
        string BindingHash, string TokenHash, string ActiveHash, string CompletionHash, string? RetiredHash)
    {
        private const int EncodedLength = 233;

        internal static LocalRevocationRecord FromReview(LocalRevocationReview review)
        {
            ArgumentNullException.ThrowIfNull(review);
            var id = review.Binding.Identity;
            if (review.TransactionId != id.TransactionId || review.StageId != review.Binding.StageId)
                throw new InvalidDataException("Local revocation review differs from its binding.");
            var result = new LocalRevocationRecord(id.TransactionId, id.SessionId, id.OfferNonce, review.StageId,
                review.Binding.Commitment(), review.TokenHash, review.ActiveCipherHash, review.CompletionCipherHash, review.RetiredCipherHash);
            result.Validate();
            return result;
        }

        internal bool Conflicts(PairingSessionIdentity identity, Guid stageId)
        {
            ArgumentNullException.ThrowIfNull(identity);
            return identity.TransactionId == Guid.Empty || identity.SessionId == Guid.Empty || identity.OfferNonce == Guid.Empty || stageId == Guid.Empty ||
                identity.TransactionId == TransactionId || identity.SessionId == SessionId || identity.OfferNonce == OfferNonce || stageId == StageId;
        }

        internal bool DeniesToken(string token) => CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(TokenHash), Convert.FromHexString(HashLocalRevocationToken(token)));

        internal byte[] Encode()
        {
            Validate();
            var result = new byte[EncodedLength];
            "NLRREV01"u8.CopyTo(result);
            TransactionId.TryWriteBytes(result.AsSpan(8, 16));
            SessionId.TryWriteBytes(result.AsSpan(24, 16));
            OfferNonce.TryWriteBytes(result.AsSpan(40, 16));
            StageId.TryWriteBytes(result.AsSpan(56, 16));
            Convert.FromHexString(BindingHash).CopyTo(result, 72);
            Convert.FromHexString(TokenHash).CopyTo(result, 104);
            Convert.FromHexString(ActiveHash).CopyTo(result, 136);
            Convert.FromHexString(CompletionHash).CopyTo(result, 168);
            if (RetiredHash is not null) { result[200] = 1; Convert.FromHexString(RetiredHash).CopyTo(result, 201); }
            return result;
        }

        internal static LocalRevocationRecord Decode(ReadOnlySpan<byte> data)
        {
            if (data.Length != EncodedLength || !data[..8].SequenceEqual("NLRREV01"u8) || data[200] > 1 ||
                data[200] == 0 && data[201..233].IndexOfAnyExcept((byte)0) >= 0)
                throw new InvalidDataException("Local revocation evidence is invalid.");
            var result = new LocalRevocationRecord(new Guid(data.Slice(8, 16)), new Guid(data.Slice(24, 16)),
                new Guid(data.Slice(40, 16)), new Guid(data.Slice(56, 16)), Convert.ToHexString(data.Slice(72, 32)),
                Convert.ToHexString(data.Slice(104, 32)), Convert.ToHexString(data.Slice(136, 32)), Convert.ToHexString(data.Slice(168, 32)),
                data[200] == 0 ? null : Convert.ToHexString(data.Slice(201, 32)));
            result.Validate();
            return result;
        }

        private void Validate()
        {
            if (TransactionId == Guid.Empty || SessionId == Guid.Empty || OfferNonce == Guid.Empty || StageId == Guid.Empty)
                throw new InvalidDataException("Local revocation identity is invalid.");
            if (BindingHash is null || TokenHash is null || ActiveHash is null || CompletionHash is null)
                throw new InvalidDataException("Local revocation digest is missing.");
            foreach (var hash in new[] { BindingHash, TokenHash, ActiveHash, CompletionHash, RetiredHash }.Where(value => value is not null))
                if (hash!.Length != 64 || hash.Any(c => !(c is >= '0' and <= '9' or >= 'A' and <= 'F')))
                    throw new InvalidDataException("Local revocation digest is invalid.");
        }

        public override string ToString() => "LocalRevocationRecord { evidence = [redacted] }";
    }
}
#endif
