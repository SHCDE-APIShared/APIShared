using APIShared.Modifiers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public sealed class EffectTests
{
    private static readonly EffectKey A = new("A", "buff"), B = new("B", "buff"), Knight = new("base", "knight");
    private static readonly EffectSubject Target = new(EffectDomain.Unit, 1, 7, 1, Knight, 2);
    private static EffectCatalog Catalog()
    {
        var c = new EffectCatalog();
        Assert.IsTrue(c.TryRegisterEffect(A));
        Assert.IsTrue(c.TryRegisterEffect(B, 10));
        return c;
    }

    [TestMethod]
    public void TrapFiltersUseCurrentVictimAndSourceWithoutDoubleCountingOrFlightLeakage()
    {
        var c = Catalog();
        var outgoing = EffectCatalog.DamageFor(HitKind.Trap, true);
        var incoming = EffectCatalog.DamageFor(HitKind.Trap, false);
        var shot = EffectCatalog.DamageFor(HitKind.Projectile, true);
        foreach (var key in new[] { outgoing, incoming, shot })
            Assert.IsTrue(c.TryRegisterValue(key, 1, 0, int.MaxValue));
        var mounted = new EffectKey("mod", "mounted");
        var type = new EffectKey("mod", "charger");
        var pitType = new EffectKey("mod", "pit");
        Assert.IsTrue(c.TryRegisterCategory(mounted, true));
        Assert.IsTrue(c.TryAssign(A, mounted, type, true));
        var pit = new EffectSubject(EffectDomain.Building, 8, 24, 24, pitType, 1);
        var variant = new EffectSubject(EffectDomain.Unit, 2, 8, 1, type, 2);
        var source = new EffectTarget(domain: EffectDomain.Building, owner: 1, type: pitType);
        var facts = new EffectContext(EffectAxis.Opponent, type);
        var filter = source.WithContext(new(EffectAxis.Opponent, mounted, true));
        var s = c.Start();
        var h = s.For(A);
        Assert.IsFalse(h.TryApply("invalid", shot, filter, 3));
        Assert.IsFalse(h.TryApply("invalid", outgoing, new EffectTarget(Target).WithContext(facts), 3));
        Assert.IsFalse(h.TryApply("invalid", outgoing, source.WithContext(new(EffectAxis.Good, type)), 3));
        Assert.IsTrue(h.TryApply("base", outgoing, source, .5m));
        Assert.IsTrue(h.TryApply("special", outgoing, filter, 3m));
        Assert.IsTrue(h.TryApply("variant", outgoing, new EffectTarget(pit).WithContext(facts), .5m));
        Assert.IsTrue(s.For(B).TryApply("armor", incoming, new EffectTarget(variant)
            .WithContext(new(EffectAxis.Opponent, pitType)), .5m));
        var bytes = s.Capture();
        s = EffectSession.Prepare(c, bytes, true);
        CollectionAssert.AreEqual(bytes, s.Capture());
        Assert.AreEqual(3, s.GetActive(pit, facts).Length);
        var attack = s.CaptureAttack(pit, HitKind.Trap);
        int Hit(AttackSnapshot a, EffectSubject victim) => s.ResolveHit(a, victim, 10, 100, 100).Damage;
        Assert.AreEqual(4, Hit(attack, variant));
        Assert.AreEqual(5, Hit(attack, Target));
        Assert.AreEqual(4, Hit(attack, variant));
        Assert.AreEqual(10, Hit(s.CaptureAttack(null, HitKind.Trap), variant));
        Assert.AreEqual(10, Hit(s.CaptureAttack(pit, HitKind.Projectile), variant));
        var other = new EffectSubject(EffectDomain.Building, 8, 25, 25, pitType, 3);
        Assert.AreEqual(5, Hit(s.CaptureAttack(other, HitKind.Trap), variant));
        Assert.IsTrue(s.For(A).TryRemove("special"));
        Assert.AreEqual(1, Hit(attack, variant));
        Assert.IsTrue(s.For(A).TryRemove("variant"));
        Assert.AreEqual(3, Hit(attack, variant));
    }

    [TestMethod]
    public void MarketLotsRespectSidePayerAndActualLargestPreview()
    {
        var c = Catalog();
        var key = EffectCatalog.MarketPrice;
        Assert.IsTrue(c.TryRegisterValue(key, 1, 0, int.MaxValue));
        var s = c.Start();
        var p = EffectSubject.Player(1);
        var wood = new EffectKey("base", "wood");
        var buy = new EffectContext(EffectAxis.Good, wood).And(EffectAxis.Trade, EffectContext.Buy);
        var sell = new EffectContext(EffectAxis.Good, wood).And(EffectAxis.Trade, EffectContext.Sell);
        var t = new EffectTarget(p);
        var h = s.For(A);
        Assert.IsFalse(h.TryApply("wrong", key, new EffectTarget(Target), 2));
        Assert.IsFalse(h.TryApply("wrong", key, t.WithContext(new(EffectAxis.Output, wood)), 2));
        Assert.IsFalse(h.TryApply("wrong", key, t.WithContext(new(EffectAxis.Trade, wood)), 2));
        Assert.IsTrue(h.TryBatch(b => b.TryApply("purchase", key, t.WithContext(buy), .5m) &&
            b.TryApply("income", key, t.WithContext(sell), 2m)));
        Assert.IsTrue(s.For(B).TryApply("extra", key, t.WithContext(buy), 1.5m));
        Assert.AreEqual(56, s.Evaluate(p, key, 75, buy));
        Assert.AreEqual(150, s.Evaluate(p, key, 75, sell));
        Assert.AreEqual(75, s.Evaluate(p, key, 75));
        Assert.AreEqual(1500, s.Evaluate(EffectSubject.Player(2), key, 1500, sell));
        Assert.AreEqual(819, s.Explain(p, key, new(410), sell).Calculated);
        Assert.AreEqual(6553, s.Evaluate(p, key, int.MaxValue, buy));
        var restored = EffectSession.Prepare(c, s.Capture(), true);
        Assert.AreEqual(56, restored.Evaluate(p, key, 75, buy));
        Assert.IsTrue(restored.For(A).TryUpdate("purchase", 0m));
        Assert.AreEqual(0, restored.Evaluate(p, key, 75, buy));
        Assert.IsTrue(restored.For(A).TryRemove("purchase"));
        Assert.AreEqual(113, restored.Evaluate(p, key, 75, buy));
    }

    [TestMethod]
    public void BatchPublishesOnceAndRejectsPartialEdits()
    {
        var c = Catalog();
        var s = c.Start();
        var h = s.For(A);
        var target = new EffectTarget(Target);
        int notifications = 0, expected = 2;
        bool partial = false;
        s.Changed += (_, e) =>
        {
            notifications++;
            partial |= s.GetActive(Target).Length != expected || h.TryRemove("a");
        };
        Assert.IsTrue(h.TryBatch(b => b.TryApply("a", EffectCatalog.MaximumHealth, target, 2) &&
            b.TryApply("b", EffectCatalog.Incoming, target, .5m)));
        var before = s.Capture();
        Assert.IsFalse(h.TryBatch(b => { b.TryRemove("missing"); return b.TryRemove("b"); }));
        Assert.IsFalse(h.TryBatch(b => b.TryUpdate("a", 3) && b.TryUpdate("a", 4)));
        Assert.IsFalse(h.TryBatch(b => b.TryRemove("a") && b.TryUpdate("b", -1)));
        Assert.ThrowsExactly<System.InvalidOperationException>(() => h.TryBatch(b =>
        { b.TryRemove("b"); throw new System.InvalidOperationException(); }));
        CollectionAssert.AreEqual(before, s.Capture());
        Assert.AreEqual(2, notifications);
        Assert.IsTrue(h.TryBatch(b => b.TryUpdate("a", 4) && b.TryUpdate("b", .25m)));
        Assert.AreEqual(40, s.Evaluate(Target, EffectCatalog.MaximumHealth, 10));
        expected = 0;
        Assert.IsTrue(h.TryBatch(b => b.TryRemove("a") && b.TryRemove("b")));
        Assert.AreEqual(6, notifications);
        Assert.IsFalse(partial);
    }

    [TestMethod]
    public void ExplainIsOrderedExactAndReaderCannotMutate()
    {
        var c = Catalog();
        var value = new EffectKey("shop", "cost");
        Assert.IsTrue(c.TryRegisterValue(value, 1, 0, 130));
        EffectSession s = null;
        bool mutated = false;
        Assert.IsTrue(c.TryRegisterReader(value, (subject, facts) =>
        {
            mutated = s.For(A).TryRemove("a");
            return new EffectBasis(120, 100, 125);
        }));
        s = c.Start();
        Assert.IsFalse(c.TryRegisterReader(value, (_, _) => null));
        Assert.IsTrue(s.For(B).TryApply("b", value, new(owner: 2), 0.8m));
        Assert.IsTrue(s.For(A).TryApply("a", value, new(Target), 1.5m));
        Assert.IsTrue(s.TryInspect(Target, value, out var result));
        Assert.IsFalse(mutated);
        Assert.AreEqual(100, result.Basis.Original);
        Assert.AreEqual(125, result.Basis.Observed);
        Assert.AreEqual("a", result.Contributions[0].Instance);
        Assert.AreEqual(6, (int)result.Numerator);
        Assert.AreEqual(5, (int)result.Denominator);
        Assert.AreEqual(130, result.Calculated);
        Assert.IsTrue(s.For(A).TryRemove("a"));
        Assert.AreEqual(2, result.Contributions.Count);
        Assert.IsFalse(s.TryInspect(Target, EffectCatalog.Outgoing, out _));
    }

    [TestMethod]
    public void ContextIsCanonicalAndSurvivesTransferSuspensionAndRepair()
    {
        var value = new EffectKey("shop", "price");
        var wood = new EffectKey("base", "wood");
        var materials = new EffectKey("shop", "materials");
        var c = Catalog();
        Assert.IsTrue(c.TryRegisterValue(value, 1, 0, 200));
        Assert.IsTrue(c.TryRegisterCategory(materials, true));
        Assert.IsTrue(c.TryAssign(A, materials, wood, true));
        var s = c.Start();
        var facts = new EffectContext(EffectAxis.Good, wood).And(EffectAxis.Trade, EffectContext.Buy);
        var filter = new EffectContext(EffectAxis.Trade, EffectContext.Buy).And(EffectAxis.Good, materials, true);
        var t = new EffectTarget(Target).WithContext(filter);
        Assert.IsTrue(s.For(A).TryApply("sale", value, t, .5m));
        Assert.IsTrue(s.For(B).TryApply("all", value, new(), 2));
        Assert.AreEqual(40, s.Evaluate(Target, value, 20));
        Assert.AreEqual(40, s.Evaluate(Target, value, 20, new(EffectAxis.Good, wood)));
        Assert.AreEqual(20, s.Evaluate(Target, value, 20, facts));
        Assert.ThrowsExactly<System.ArgumentException>(() => s.GetActive(Target, filter));
        Assert.ThrowsExactly<System.ArgumentException>(() => facts.And(EffectAxis.Good, wood));
        var next = new EffectSubject(Target.Domain, Target.Id, Target.GlobalId, Target.Generation, Knight, 3);
        s.Transition(Target, next);
        var data = s.Capture();
        var repaired = EffectSession.Prepare(c, data, true);
        CollectionAssert.AreEqual(data, repaired.Capture());
        Assert.AreEqual(2, repaired.GetActive(next, facts).Length);
        var absent = EffectSession.Prepare(new EffectCatalog(), data, false);
        var resumed = EffectSession.Prepare(c, absent.Capture(), true);
        Assert.IsTrue(resumed.For(A).TryResume(resumed.For(A).GetSuspended()[0]));
        Assert.AreEqual(10, resumed.Evaluate(next, value, 20, facts));
        Assert.ThrowsExactly<System.IO.InvalidDataException>(() => EffectSession.Prepare(new EffectCatalog(), data, true));
    }

    [TestMethod]
    public void DefenseMatchesLaunchTypeAndNeverReusesAnotherAttackersRatio()
    {
        var c = Catalog();
        var s = c.Start();
        var target = new EffectTarget(Target).WithContext(new EffectContext(EffectAxis.Opponent, Knight));
        Assert.IsFalse(s.For(A).TryApply("bad", EffectCatalog.Outgoing, target, 2));
        Assert.IsTrue(s.For(A).TryApply("armor", EffectCatalog.Incoming, target, .5m));
        var other = new EffectSubject(EffectDomain.Unit, 2, 1, 1, new("variant", "knight"), 1);
        int Hit(EffectSubject? source) => s.ResolveHit(s.CaptureAttack(source, HitKind.Projectile), Target, 10, 100, 100).Damage;
        Assert.AreEqual(5, Hit(Target));
        Assert.AreEqual(10, Hit(other));
        Assert.AreEqual(5, Hit(Target));
        Assert.AreEqual(10, Hit(null));
    }

    [TestMethod]
    public void MovementCacheTracksOwnerAndDelayWithoutAllocatingOnHits()
    {
        var catalog = Catalog();
        Assert.IsTrue(catalog.TryRegisterValue(EffectCatalog.MovementSpeed, 1, 0, int.MaxValue));
        var s = catalog.Start();
        Assert.IsTrue(s.For(A).TryApply("march", EffectCatalog.MovementSpeed, new(owner: 2), 2m));
        var transferred = new EffectSubject(Target.Domain, Target.Id, Target.GlobalId, Target.Generation, Target.Type, 1);
        Assert.AreEqual(1, (int)s.StepDelay(Target, 3));
        Assert.AreEqual(3, (int)s.StepDelay(transferred, 3));
        Assert.AreEqual(2, (int)s.StepDelay(Target, 5));
        // Warm up the same loop and tiered code before measuring the second pass.
        static int Hits(EffectSession session)
        {
            int value = 0;
            for (int i = 0; i < 10000; i++) value += session.StepDelay(Target, 5);
            return value;
        }
        Assert.AreEqual(20000, Hits(s));
        long before = GC.GetAllocatedBytesForCurrentThread();
        int sum = Hits(s);
        long used = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.AreEqual(20000, sum);
        Assert.AreEqual(0L, used);
    }

    [TestMethod]
    public void FamilyFactorsKeepLaunchAndContactSeparate()
    {
        var c = Catalog();
        var outgoing = EffectCatalog.DamageFor(HitKind.Projectile, true);
        var incoming = EffectCatalog.DamageFor(HitKind.Fire, false);
        Assert.IsTrue(c.TryRegisterValue(outgoing, 1, 0, int.MaxValue));
        Assert.IsTrue(c.TryRegisterValue(incoming, 1, 0, int.MaxValue));
        var s = c.Start();
        var a = s.For(A);
        Assert.IsTrue(a.TryApply("bow", outgoing, new(Target), 2m));
        Assert.IsTrue(a.TryApply("fire", incoming, new(Target), 0.5m));
        Assert.IsTrue(a.TryApply("all", EffectCatalog.Incoming, new(Target), 1.5m));
        var shot = s.CaptureAttack(Target, HitKind.Projectile);
        Assert.AreEqual(15, s.ResolveHit(s.CaptureAttack(Target, HitKind.Melee), Target, 10, 100, 100).Damage);
        Assert.AreEqual(8, s.ResolveHit(s.CaptureAttack(null, HitKind.Fire), Target, 10, 100, 100).Damage);
        Assert.IsTrue(a.TryRemove("bow"));
        Assert.AreEqual(30, s.ResolveHit(shot, Target, 10, 100, 100).Damage);
        Assert.AreEqual(15, s.ResolveHit(s.CaptureAttack(Target, HitKind.Projectile), Target, 10, 100, 100).Damage);
    }

    [TestMethod]
    public void LiveValuesFollowOwnersVariantsAndRestoredDemand()
    {
        var c = Catalog();
        var variant = new EffectKey("mod", "unit-variant/guard");
        Assert.IsTrue(c.TryRegisterCategory(A, true));
        Assert.IsTrue(c.TryAssign(A, A, variant, true));
        foreach (var key in new[] { EffectCatalog.MovementSpeed, EffectCatalog.TaxIncome,
            EffectCatalog.RecruitmentGold, EffectCatalog.Production })
            Assert.IsTrue(c.TryRegisterValue(key, 1, 0, int.MaxValue));
        var s = c.Start();
        var a = s.For(A);
        var b = s.For(B);
        Assert.IsFalse(s.Has(EffectCatalog.MovementSpeed));
        Assert.IsTrue(a.TryApply("fast", EffectCatalog.MovementSpeed, new(Target), 2m));
        Assert.IsTrue(b.TryApply("slow", EffectCatalog.MovementSpeed, new(owner: 2), 0.5m));
        Assert.IsTrue(a.TryApply("income", EffectCatalog.TaxIncome, new(EffectSubject.Player(2)), 1.5m));
        Assert.IsTrue(a.TryApply("gold", EffectCatalog.RecruitmentGold, new(owner: 2, categories: new[] { A }), 0.5m));
        Assert.IsFalse(a.TryApply("existing", EffectCatalog.RecruitmentGold, new(Target), 2m));
        Assert.IsTrue(b.TryApply("gold", EffectCatalog.RecruitmentGold, new(type: variant), 1.5m));
        Assert.AreEqual(3, (int)s.StepDelay(Target, 3));
        Assert.AreEqual(8, s.RecruitmentPrice(2, variant, 10));
        Assert.AreEqual(15, s.RecruitmentPrice(1, variant, 10));
        Assert.AreEqual(10, s.RecruitmentPrice(2, Knight, 10));
        var home = new EffectSubject(EffectDomain.Building, 4, 8, 2, new("mod","mill"), 2);
        Assert.IsTrue(a.TryApply("output", EffectCatalog.Production, new(home), 1.25m));
        var restored = EffectSession.Prepare(c, s.Capture(), true);
        Assert.IsTrue(restored.Has(EffectCatalog.MovementSpeed));
        Assert.AreEqual(8, restored.RecruitmentPrice(2, variant, 10));
        Assert.AreEqual(15, restored.Evaluate(EffectSubject.Player(2), EffectCatalog.TaxIncome, 10));
        Assert.AreEqual(10, restored.Evaluate(EffectSubject.Player(1), EffectCatalog.TaxIncome, 10));
        restored.GetRatio(home, EffectCatalog.Production, 2, out var n, out var d);
        Assert.IsTrue(n * 2 == d * 5);
        Assert.IsTrue(restored.For(B).TryRemove("slow"));
        Assert.AreEqual(1, (int)restored.StepDelay(Target, 3));
        Assert.IsTrue(restored.For(A).TryRemove("fast"));
        Assert.IsFalse(restored.Has(EffectCatalog.MovementSpeed));
        Assert.IsTrue(a.TryRemove("fast"));
        Assert.AreEqual(7, (int)s.StepDelay(Target, 3));
        Assert.IsTrue(b.TryRemove("slow"));
        Assert.AreEqual(3, (int)s.StepDelay(Target, 3));
    }

    [TestMethod]
    public void StackIndependentOfRemovalOrderAndGeneration()
    {
        var c = Catalog();
        Assert.IsTrue(c.TryRegisterCategory(A, true));
        Assert.IsTrue(c.TryRegisterCategory(B, false));
        Assert.IsFalse(c.TryAssign(A, B, Knight, true));
        Assert.IsTrue(c.TryAssign(B, A, Knight, true, 20));
        Assert.IsTrue(c.TryAssign(A, A, Knight, false, 10));
        var s = c.Start(); var a = s.For(A); var b = s.For(B);
        var hp = EffectCatalog.MaximumHealth;
        Assert.IsTrue(a.TryApply("one", hp, new(Target), 1.01m, 100));
        Assert.IsTrue(b.TryApply("two", hp, new(owner: 2, categories: new[] { A, A }), 1.01m));
        Assert.AreEqual(41, s.Evaluate(Target, hp, 40));
        Assert.AreEqual(B, s.GetActive(Target)[0].Definition);
        Assert.IsFalse(a.TryApply("one", hp, new(Target), 2));
        Assert.IsTrue(a.TryRemove("one"));
        Assert.AreEqual(40, s.Evaluate(Target, hp, 40));
        for (int i = 0; i < 20; i++) Assert.IsTrue(a.TryApply(i.ToString(), hp, new(Target), 1.01m));
        Assert.AreEqual(246, s.Evaluate(Target, hp, 200));
        var next = new EffectSubject(EffectDomain.Unit, 1, 7, 2, Knight, 2);
        s.Transition(Target, next);
        Assert.AreEqual(202, s.Evaluate(next, hp, 200));
        Assert.IsTrue(b.TryRemove("two"));
        Assert.AreEqual(200, s.Evaluate(next, hp, 200));
    }

    [TestMethod]
    public void ShotRetainsAttackAndRescueChargesExactlyOnce()
    {
        var s = Catalog().Start();
        s.For(A).TryApply("shot", EffectCatalog.Outgoing, new(Target), 1.5m);
        var shot = s.CaptureAttack(Target, HitKind.Projectile, 3);
        s.For(A).TryRemove("shot");
        s.For(B).TryApply("armor", EffectCatalog.Incoming, new(Target), 0.8m);
        var result = s.ResolveHit(shot, Target, 100, 100, 150, new[] { new HitRule(A, 10, rescue: true), new HitRule(B, rescue: true) });
        Assert.AreEqual(120, result.BeforeLimits);
        Assert.AreEqual(99, result.Damage);
        Assert.IsTrue(result.TryComplete(Target, 1, 0, true, out var debit));
        Assert.AreEqual(B, debit.Value);
        Assert.IsFalse(result.TryComplete(Target, 1, 0, true, out _));
        var prevented = s.ResolveHit(shot, Target, 100, 100, 150, new[] { new HitRule(A, prevent: true), new HitRule(B, minimum: 1, rescue: true) });
        Assert.AreEqual(0, prevented.Damage);
        Assert.IsTrue(prevented.TryComplete(Target, 100, 0, true, out var none));
        Assert.IsFalse(none.HasValue);
    }

    [TestMethod]
    public void LimitsReportAfterDecisionAndDoNotRestart()
    {
        var s = Catalog().Start();
        var shot = s.CaptureAttack(null, HitKind.Fire);
        int notifications = 0, final = 0;
        s.ModifierConflictDetected += (hit, conflict) => { notifications++; final = hit.Damage; };
        var a = new HitRule(A, minimum: .15m);
        var b = new HitRule(B, 1, maximum: .10m);
        Assert.AreEqual(30, s.ResolveHit(shot, Target, 25, 200, 200, new[] { b, a }).Damage);
        Assert.AreEqual(30, final);
        Assert.AreEqual(20, s.ResolveHit(shot, Target, 25, 200, 200, new[] { a, new HitRule(B, -1, maximum: .10m) }).Damage);
        Assert.AreEqual(2, notifications);
        Assert.AreEqual(22, s.ResolveHit(shot, Target, 20, 200, 200, new[] { new HitRule(A, factor: 1.04m), new HitRule(B, factor: 1.06m) }).Damage);
    }

    [TestMethod]
    public void UnencodableIdentifiersCannotBreakTheNextSave()
    {
        var s = Catalog().Start();
        foreach (var invalid in new[] { "a\uD800", "\uDC00", "\uD800x" })
        {
            Assert.IsFalse(s.For(A).TryApply(invalid, EffectCatalog.MaximumHealth, new(Target), 2));
            Assert.ThrowsExactly<ArgumentException>(() => new EffectKey("mod", invalid));
        }
        Assert.IsTrue(s.For(A).TryApply("ok\U0001F3F0", EffectCatalog.MaximumHealth, new(Target), 2));
        CollectionAssert.AreEqual(s.Capture(), EffectSession.Prepare(Catalog(), s.Capture(), true).Capture());
    }

    [TestMethod]
    public void SuspendedClockDoesNotCountPauseOrWrapAnUnknownInterval()
    {
        var s = Catalog().Start();
        Assert.IsTrue(s.For(A).TryApply("time", EffectCatalog.MaximumHealth, new(Target), 2));
        var absent = EffectSession.Prepare(new EffectCatalog(), s.Capture(), false);
        var later = EffectSession.Prepare(new EffectCatalog(), absent.Capture(long.MaxValue), false);
        var paused = later.Capture(0);
        CollectionAssert.AreEqual(paused, later.Capture(0));
        Assert.AreEqual(long.MaxValue, EffectSession.Prepare(Catalog(), paused, false).For(A).GetSuspended().Single().InactiveTicks);
        foreach (long delta in new long[] { -1, 1 })
        {
            var unknown = EffectSession.Prepare(new EffectCatalog(), later.Capture(delta), false);
            var returned = EffectSession.Prepare(Catalog(), unknown.Capture(123), false);
            Assert.AreEqual(-1L, returned.For(A).GetSuspended().Single().InactiveTicks);
        }
    }

    [TestMethod]
    public void SaveWhileMissingAndResumeOnce()
    {
        var c = Catalog();
        var s = c.Start();
        s.For(A).TryApply("temporary", EffectCatalog.MaximumHealth, new(Target), 1.5m, state: new byte[] { 30 });
        var saved = s.Capture();
        var absent = EffectSession.Prepare(new EffectCatalog(), saved, false);
        Assert.AreEqual(0, absent.GetActive(Target).Length);
        var again = EffectSession.Prepare(new EffectCatalog(), absent.Capture(10), false);
        var restored = EffectSession.Prepare(c, again.Capture(10), false);
        var handle = s.For(A);
        s.Commit(restored);
        EffectInstance pending = null;
        s.SuspendedRestored += e => pending = e;
        s.NotifySuspended();
        Assert.AreEqual(20L, pending.InactiveTicks);
        Assert.AreEqual(30, (int)handle.GetState("temporary")[0]);
        Assert.IsTrue(handle.TryResume(pending));
        Assert.IsFalse(handle.TryResume(pending));
        Assert.AreEqual(150, s.Evaluate(Target, EffectCatalog.MaximumHealth, 100));
    }

    [TestMethod]
    public void CustomProductionSurvivesStrictRepairAndIsAppliedOnlyToOwner()
    {
        var c = Catalog();
        var production = new EffectKey("economy", "production");
        Assert.IsTrue(c.TryRegisterValue(production, 2, 0, 500));
        var s = c.Start();
        var player = EffectSubject.Player(2);
        Assert.IsTrue(s.For(A).TryApply("festival", production, new(domain: EffectDomain.Player, owner: 2), 1.01m));
        Assert.IsTrue(s.For(B).TryApply("council", production, new(player), 1.01m));
        var bytes = s.Capture();
        var restored = EffectSession.Prepare(c, bytes, true);
        restored.GetRatio(player, production, 200, out var n, out var d);
        Assert.IsTrue(n * 50 == 10201 * d);
        Assert.AreEqual(200, restored.Evaluate(EffectSubject.Player(1), production, 200));
        Assert.AreEqual(500, restored.Evaluate(player, production, 600));
        CollectionAssert.AreEqual(bytes, restored.Capture());
        Assert.ThrowsExactly<System.IO.InvalidDataException>(() => EffectSession.Prepare(Catalog(), bytes, true));
        Assert.ThrowsExactly<System.IO.InvalidDataException>(() => EffectSession.Prepare(c, new byte[12], true));
    }

    [TestMethod]
    public void OwnershipAndTypeChangesRetireOnlyBoundContributions()
    {
        var s = Catalog().Start();
        var handle = s.For(A);
        var source = new EffectSubject(EffectDomain.Unit, 2, 8, 2, Knight, 2);
        Assert.IsTrue(handle.TryApply("follow", EffectCatalog.Outgoing, new(Target), 2, source: source, binding: EffectBinding.SameOwner));
        Assert.IsTrue(handle.TryApply("loyal", EffectCatalog.Outgoing, new(Target), 2, binding: EffectBinding.TargetOwner));
        Assert.IsTrue(handle.TryApply("type", EffectCatalog.Outgoing, new(type: Knight), 2));
        var moved = new EffectSubject(EffectDomain.Unit, 1, 7, 1, Knight, 3);
        EffectChange? last = null;
        s.Changed += (reason, e) => last = reason;
        s.Transition(Target, moved);
        Assert.AreEqual(EffectChange.OwnerChanged, last);
        Assert.AreEqual(1, s.GetActive(moved).Length);
        s.Transition(source, new EffectSubject(EffectDomain.Unit, 2, 8, 2, Knight, 3));
        Assert.AreEqual(2, s.GetActive(moved).Length);
        s.Transition(moved, new EffectSubject(EffectDomain.Unit, 1, 7, 1, B, 3));
        Assert.AreEqual(EffectChange.TypeChanged, last);
        Assert.IsFalse(handle.TryRemove("follow"));
        Assert.AreEqual(1, s.GetActive(Target).Length);
    }

    [TestMethod]
    public void RepeatedContactsUseCurrentGenerationOwnerAndRestoredFactors()
    {
        var c = Catalog();
        var s = c.Start();
        var handle = s.For(A);
        var attack = s.CaptureAttack(null, HitKind.Fire);
        var empty = s.Capture();
        Assert.IsTrue(handle.TryApply("armor", EffectCatalog.Incoming, new(Target, owner: 2), .5m));
        var moved = new EffectSubject(EffectDomain.Unit, 1, 7, 1, Knight, 3);
        var next = new EffectSubject(EffectDomain.Unit, 1, 7, 2, Knight, 2);
        int Damage(EffectSubject target) => s.ResolveHit(attack, target, 200, 500, 500).Damage;
        Assert.AreEqual(100, Damage(Target));
        Assert.AreEqual(200, Damage(moved));
        Assert.AreEqual(100, Damage(Target));
        Assert.AreEqual(200, Damage(next));
        Assert.IsTrue(handle.TryUpdate("armor", .25m));
        Assert.AreEqual(50, Damage(Target));
        s.Commit(EffectSession.Prepare(c, empty, true));
        Assert.AreEqual(200, Damage(Target));
    }

    [TestMethod]
    public void MeasureStableContactCosts()
    {
        foreach (int count in new[] { 0, 1, 3, 5, 50 })
        {
            var s = Catalog().Start();
            var handle = s.For(A);
            for (int i = 0; i < count; i++)
                Assert.IsTrue(handle.TryApply(i.ToString(), EffectCatalog.Incoming, new(Target), 2m));
            const int samples = 10000;
            int Hit() => s.ResolveHit(s.CaptureAttack(Target, HitKind.Melee), Target, 1, 500, 500).Damage;
            int expected = Hit();
            Assert.AreEqual(count < 31 ? 1 << count : int.MaxValue, expected);
            var timer = new System.Diagnostics.Stopwatch();
            long start = System.GC.GetAllocatedBytesForCurrentThread(), total = 0;
            timer.Start();
            for (int i = 0; i < samples; i++) total += Hit();
            timer.Stop();
            long allocated = System.GC.GetAllocatedBytesForCurrentThread() - start;
            Assert.AreEqual((long)expected * samples, total);
            System.Console.WriteLine($"effects={count} ns/hit={timer.Elapsed.TotalNanoseconds / samples:F0} bytes/hit={allocated / samples} archive={s.Capture().Length}");
        }
    }

    [TestMethod]
    public void HeavyProjectileCanKillAboveThresholdEvenWithHigherHealth()
    {
        var s = Catalog().Start();
        var attack = s.CaptureAttack(null, HitKind.Projectile);
        var rules = new[] { new HitRule(A, rescue: true) };
        var result = s.ResolveContactHit(attack, Target, 30000, 50000, 50000, rules, true, 20000);
        Assert.IsNotNull(result.Rescue);
        Assert.AreEqual(49999, result.Damage);
        Assert.IsTrue(result.TryComplete(Target, 1, 0, true, out var paid));
        Assert.AreEqual(A, paid.Value);
        Assert.IsNull(s.ResolveContactHit(attack, Target, 20000, 50000, 50000, rules, true, 20000).Rescue);
    }

    [TestMethod]
    public void ShieldAndCancelledContactsNeverSpendRescue()
    {
        var s = Catalog().Start();
        foreach (HitKind kind in System.Enum.GetValues<HitKind>())
        {
            var attack = s.CaptureAttack(null, kind);
            var rules = new[] { new HitRule(A, rescue: true) };
            var shield = s.ResolveHit(attack, Target, 200, 30, 100, rules, false);
            Assert.IsNull(shield.Rescue);
            Assert.IsTrue(shield.TryComplete(Target, 30, 25, true, out var paid));
            Assert.IsFalse(paid.HasValue);
            var cancelled = s.ResolveHit(attack, Target, 200, 30, 100, rules);
            Assert.IsTrue(cancelled.TryComplete(Target, 1, 0, false, out paid));
            Assert.IsFalse(paid.HasValue);
            Assert.AreEqual(0, s.ResolveHit(attack, Target, 0, 30, 100, new[] { new HitRule(B, minimum: 1) }).Damage);
        }
    }

    [TestMethod]
    public void ProportionalHealthPreservesInjuryAndRemainder()
    {
        var hp = new EffectHealth(60, 100);
        Assert.AreEqual(90, hp.Scale(60, 150));
        Assert.AreEqual(40, hp.Scale(60, 100));
        hp = new EffectHealth(1, 100);
        int current = 1;
        foreach (int max in new[] { 150, 188, 125, 100 }) current = hp.Scale(current, max);
        Assert.AreEqual(1, current);
        Assert.AreEqual(0, hp.Scale(0, 150));
    }
}
