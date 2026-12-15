using Domain.Common;
using Domain.Enums;

namespace Domain.Entities;

public class CreditTransaction : EntityBase
{
    public Guid UserAccountId { get; private set; }
    public CreditTransactionType Type { get; private set; }
    public int Amount { get; private set; }
    public int BalanceAfter { get; private set; }
    public string Reason { get; private set; } = string.Empty;
    public string? ExternalReference { get; private set; }

    protected CreditTransaction() { }

    public CreditTransaction(
        Guid userAccountId,
        CreditTransactionType type,
        int amount,
        int balanceAfter,
        string reason,
        string? externalReference = null)
    {
        if (userAccountId == Guid.Empty)
            throw new ArgumentException("UserAccountId é obrigatório.", nameof(userAccountId));

        if (amount == 0)
            throw new ArgumentException("A quantidade de créditos deve ser diferente de zero.", nameof(amount));

        if (balanceAfter < 0)
            throw new ArgumentOutOfRangeException(nameof(balanceAfter), "O saldo após a transação não pode ser negativo.");

        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("O motivo da movimentação de créditos é obrigatório.", nameof(reason));

        UserAccountId = userAccountId;
        Type = type;
        Amount = amount;
        BalanceAfter = balanceAfter;
        Reason = reason.Trim();
        ExternalReference = string.IsNullOrWhiteSpace(externalReference) ? null : externalReference.Trim();
    }
}
