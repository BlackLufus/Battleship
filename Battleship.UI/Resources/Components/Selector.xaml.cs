using System.Windows;
using System.Windows.Controls;

namespace Battleship.UI.Resources.Components
{
    /// <summary>
    /// Interaktionslogik für Selector.xaml
    /// </summary>
    public partial class Selector : UserControl
    {
        private int selectedIndex = -1;

        public Selector()
        {
            InitializeComponent();

            // Jede Selector-Instanz erhält ihre eigene Liste.
            Items = new List<(string, object)>();
        }

        public static readonly DependencyProperty SelectedItemProperty =
            DependencyProperty.Register(
                nameof(SelectedItem),
                typeof(string),
                typeof(Selector),
                new PropertyMetadata(string.Empty)
            );

        public string SelectedItem
        {
            get { return (string)GetValue(SelectedItemProperty); }
            set { SetValue(SelectedItemProperty, value); }
        }

        public static readonly DependencyProperty IndexProperty = DependencyProperty.Register(
            nameof(Index),
            typeof(int),
            typeof(Selector),
            new PropertyMetadata(0)
        ); // Standardwert 0

        public int Index
        {
            get { return (int)GetValue(IndexProperty); }
            set { SetValue(IndexProperty, value); }
        }

        // DependencyProperty für die Items (Liste von Strings)
        public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
            nameof(Items),
            typeof(List<(string, object)>),
            typeof(Selector),
            new PropertyMetadata(new List<(string, object)>())
        );

        // Eigenschaft für die Liste
        public List<(string, object)> Items
        {
            get { return (List<(string, object)>)GetValue(ItemsProperty); }
            set { SetValue(ItemsProperty, value); }
        }

        public int SelectedIndex
        {
            get { return selectedIndex; }
            set { SetSelectedItem(value); }
        }

        public object? SelectedValue
        {
            get { return selectedIndex >= 0 && selectedIndex < Items.Count ? Items[selectedIndex].Item2 : null; }
        }

        private void SetSelectedItem(int index)
        {
            if (Items == null)
                return;

            if (index < 0 || index >= Items.Count)
                index = 0;

            selectedIndex = index;
            SelectedItem = Items[index].Item1;

            UpdateArrowStates();
        }

        private void UpdateArrowStates()
        {
            LeftArrow.IsEnabled =
                selectedIndex > 0;

            RightArrow.IsEnabled =
                Items != null && selectedIndex < Items.Count - 1;
        }

        // Linker Pfeil-Click-Event-Handler
        private void LeftArrow_Click(object sender, RoutedEventArgs e)
        {
            SetSelectedItem(selectedIndex - 1);
        }

        // Rechter Pfeil-Click-Event-Handler
        private void RightArrow_Click(object sender, RoutedEventArgs e)
        {
            SetSelectedItem(selectedIndex + 1);
        }

        private void UserControl_Loaded(object sender, RoutedEventArgs e)
        {
            if (Items != null && Items.Count > 0)
            {
                SetSelectedItem(Index);
            }
            else
            {
                UpdateArrowStates();
            }
        }
    }
}
