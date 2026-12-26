// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

// The analyzer doesn't know event maps yet, so it reports events named by a map as unregistered
#pragma warning disable EVTC001

namespace Eventuous.Sut.Domain.Accounts;

// Domain
public readonly record struct Money(decimal Value) {
    public static Money operator +(Money a, Money b) => new(a.Value + b.Value);
}

public record AccountId(string Value) : Id(Value);

public record Deposited(Money Amount);

public record DayClosed;

public record PeriodOpened(decimal OpeningAmount);

public record BalanceBroughtForward(Money Balance);

public record AccountState : State<AccountState> {
    public Money Balance { get; init; } = new(0);

    public AccountState() {
        On<Deposited>((s, e) => s with { Balance = s.Balance + e.Amount });
        On<PeriodOpened>((_, e) => new AccountState { Balance = new(e.OpeningAmount) });
        On<BalanceBroughtForward>((_, e) => new AccountState { Balance = e.Balance });
    }
}

public record FraudDetectionState : State<FraudDetectionState> {
    public int DepositCount { get; init; }

    public FraudDetectionState() {
        On<Deposited>((s, _) => s with { DepositCount = s.DepositCount + 1 });
    }
}

// Persistence contracts
public record DepositV1(long Cents);

public record DepositV2(decimal Amount);

public record BalanceV1(decimal Amount);

public static class AccountEventMap {
    public static EventMap Create()
        => EventMap.Create(m => {
                m.Map<DayClosed>("account.day-closed.v1");
                m.Map<PeriodOpened>("account.period-opened.v1");

                m.Map<Deposited, DepositV2>(
                    "account.deposited.v2",
                    toStored: e => new(e.Amount.Value),
                    toDomain: e => new(new Money(e.Amount))
                );
                m.Read<DepositV1, Deposited>(
                    "account.deposited.v1",
                    e => new(new Money(e.Cents / 100m))
                );

                m.Map<BalanceBroughtForward, BalanceV1>(
                    "account.balance.v1",
                    toStored: e => new(e.Balance.Value),
                    toDomain: e => new(new Money(e.Amount))
                );
            }
        );
}
