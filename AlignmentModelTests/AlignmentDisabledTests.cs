using GS.Server.Alignment;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AlignmentModelTests
{
    [TestClass]
    public class AlignmentDisabledTests
    {
        [TestMethod]
        public void AlignmentCannotBeSwitchedOn()
        {
            AlignmentSettings.IsAlignmentOn = true;

            Assert.IsFalse(AlignmentSettings.IsAlignmentOn);
        }
    }
}
