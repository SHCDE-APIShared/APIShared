using ExtendedData;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Xml.Linq;

namespace APISharedTests
{
    [TestClass]
    public sealed class StandaloneTrailCompatibilityTests
    {
        [TestMethod]
        public void DistinguishesOldProviderFromRetirementAndUnrelatedAssets()
        {
            Assert.IsTrue(StandaloneTrailCompatibility.OwnsTrails("ExtendedData_Serp", "Extended Data"));
            Assert.IsFalse(StandaloneTrailCompatibility.OwnsTrails("ExtendedData_Serp", "Extended Data (retired)"));
            Assert.IsFalse(StandaloneTrailCompatibility.OwnsTrails("AnotherMod", "Extended Data"));
        }

        [TestMethod]
        public void LeavesUnrelatedOperationsInOrderEvenInMixedDocuments()
        {
            var patch = XDocument.Parse("<Patch><Operation id='A'/><Operation APISharedTrail='integrated'/>" +
                "<Operation id='B'/><Operation APISharedTrail='integrated'/></Patch>");
            StandaloneTrailCompatibility.RemoveIntegratedOperations(patch);
            StandaloneTrailCompatibility.RemoveIntegratedOperations(patch);
            Assert.IsTrue(XNode.DeepEquals(patch, XDocument.Parse("<Patch><Operation id='A'/><Operation id='B'/></Patch>")));
        }
    }
}
