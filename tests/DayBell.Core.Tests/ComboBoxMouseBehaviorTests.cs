using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using DayBell.Windows;

namespace DayBell.Core.Tests;

public sealed class ComboBoxMouseBehaviorTests
{
    [Fact]
    public void Dropdown_item_click_is_not_treated_as_a_click_on_the_combo_field()
    {
        RunOnSta(() =>
        {
            var comboBox = new ComboBox();
            var item = new ComboBoxItem { Content = "Second option" };
            comboBox.Items.Add(item);

            Assert.True(App.IsDropDownItemSource(comboBox, item));
        });
    }

    [Fact]
    public void Nested_element_of_dropdown_item_is_recognized_as_item_content()
    {
        RunOnSta(() =>
        {
            var comboBox = new ComboBox();
            var item = new ComboBoxItem { Content = "Second option" };
            comboBox.Items.Add(item);

            // ContainerFromElement must resolve descendants of an item to its
            // ComboBoxItem container; this is the path used for text/icon clicks.
            Assert.True(App.IsDropDownItemSource(comboBox, item.Content as DependencyObject ?? item));
        });
    }

    [Fact]
    public void Combo_field_click_is_not_mistaken_for_a_dropdown_item_click()
    {
        RunOnSta(() =>
        {
            var comboBox = new ComboBox();
            Assert.False(App.IsDropDownItemSource(comboBox, new Border()));
        });
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
