using System.Diagnostics.CodeAnalysis;
using Remote.Adb.Core.Common;

namespace Remote.Adb.Core.UnitTests.Common;

[SuppressMessage("ReSharper", "InconsistentNaming")]
public class AndroidApiLevelsTests
{
    public class When_Label_Is_Called : AndroidApiLevelsTests
    {
        [TestCase(28, "Android 9 (Pie)")]
        [TestCase(29, "Android 10 (Quince Tart)")]
        [TestCase(30, "Android 11 (Red Velvet Cake)")]
        [TestCase(31, "Android 12 (Snow Cone)")]
        [TestCase(32, "Android 12L (Snow Cone v2)")]
        [TestCase(36, "Android 16 (Baklava)")]
        public void It_includes_the_codename(int apiLevel, string expected)
        {
            Assert.That(AndroidApiLevels.Label(apiLevel), Is.EqualTo(expected));
        }

        [Test]
        public void It_falls_back_to_the_api_level_when_unknown()
        {
            Assert.That(AndroidApiLevels.Label(99), Is.EqualTo("API 99"));
        }
    }
}
