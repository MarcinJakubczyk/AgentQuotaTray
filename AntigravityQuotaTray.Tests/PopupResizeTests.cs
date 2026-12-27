using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using AntigravityQuotaTray.UI;

namespace AntigravityQuotaTray.Tests;

[Collection("Tray and WPF integration")]
public sealed class PopupResizeTests
{
    [Fact]
    public void RangeSelectorAcrossOwnerEdgeDoesNotResizeOwner()
    {
        SessionTrayTests.RunSta(() =>
        {
            var combo = new ComboBox { Width = 62, Items = { "6h", "24h", "7d" } };
            var preview = new Popup { Child = combo };
            var owner = new Window
            {
                Content = preview, Width = 240, Height = 140, ShowActivated = false,
                ShowInTaskbar = false, Opacity = 0
            };
            try
            {
                owner.Show();
                preview.IsOpen = true;
                combo.UpdateLayout();
                var edge = owner.ActualWidth - 1;
                Assert.True(PopupResize.IsResizeTarget(owner, new Point(edge, 50), owner));
                Assert.False(PopupResize.IsResizeTarget(owner, new Point(edge + 30, 50), owner));
                foreach (var x in new[] { 3, 31, 59 })
                {
                    var hit = combo.InputHitTest(new Point(x, combo.ActualHeight / 2));
                    Assert.NotNull(hit);
                    Assert.False(PopupResize.IsResizeTarget(owner, new Point(edge + x - 31, 50), hit));
                }
            }
            finally
            {
                preview.IsOpen = false;
                owner.Close();
            }
        });
    }
}
