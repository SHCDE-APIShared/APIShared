using System;
using System.Linq;
using APIShared.Automation;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SHCDESE.Interop;
using SHCDESE.Interop.Enums;

namespace APISharedTests
{
    [TestClass]
    public sealed class AutomationSetupTests
    {
        [TestMethod]
        public void EveryAcceptedNativeLordMapsToItsVanillaLobbyType()
        {
            // The names/order are the actual audited Vanilla SkirmishAIAddClick
            // builtin cases 0..28; their native AILords equivalents are 1..29.
            var expected=new[]{AILords.SK_RAT,AILords.SK_SNAKE,AILords.SK_PIG,AILords.SK_WOLF,
                AILords.SK_SALADIN,AILords.SK_CALIPH,AILords.SK_SULTAN,AILords.SK_RICHARD,
                AILords.SK_FREDERICK,AILords.SK_PHILLIP,AILords.SK_WAZIR,AILords.SK_EMIR,
                AILords.SK_NIZAR,AILords.SK_SHERIFF,AILords.SK_MARSHAL,AILords.SK_ABBOT,
                AILords.SK_JEWEL,AILords.SK_SENTINEL,AILords.SK_NOMAD,AILords.SK_KAHIN,
                AILords.SK_CANARY,AILords.SK_TRADER,AILords.SK_SERGEANT,AILords.SK_LIONESS,
                AILords.SK_CROCODILE,AILords.SK_BALDWIN,AILords.SK_BULLSEYE,AILords.SK_DLC4A,AILords.SK_DLC4B};
            CollectionAssert.AreEqual(expected,Enum.GetValues(typeof(AILords)).Cast<AILords>()
                .Where(l=>l>AILords.SK_NULL && l<AILords.SK_X1).ToArray());
            for(int lobbyType=0;lobbyType<expected.Length;lobbyType++)
                Assert.AreEqual(lobbyType,AutomationRun.SkirmishLobbyLordType(expected[lobbyType]),expected[lobbyType].ToString());
        }
        [TestMethod]
        public void SentinelsCustomSlotsAndUndefinedLordsAreRejected()
        {
            foreach(var lord in new[]{AILords.SK_NULL,AILords.SK_X1,AILords.SK_X8,AILords.SK_TEMP,(AILords)uint.MaxValue})
                Assert.ThrowsExactly<ArgumentOutOfRangeException>(()=>AutomationRun.SkirmishLobbyLordType(lord));
        }
    }
}
