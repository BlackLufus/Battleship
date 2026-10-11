using Battleship.Core.Global;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Navigation;
using System.Windows.Shapes;

namespace Battleship.UI.Resources.Components
{
    /// <summary>
    /// Interaktionslogik für OnlineModeEntry.xaml
    /// </summary>
    public partial class OnlineModeEntry : UserControl
    {
        public OnlineModeEntry()
        {
            InitializeComponent();

            this.DataContext = this;
        }

        public static readonly DependencyProperty UsernameProperty =
            DependencyProperty.Register(
                nameof(Username),
                typeof(string),
                typeof(OnlineModeEntry),
                new PropertyMetadata(string.Empty));

        public string Username
        {
            get => (string)GetValue(UsernameProperty);
            set => SetValue(UsernameProperty, value);
        }

        public static readonly DependencyProperty UIDProperty =
            DependencyProperty.Register(
                nameof(UID),
                typeof(string),
                typeof(OnlineModeEntry),
                new PropertyMetadata(string.Empty));

        public string UID
        {
            get => (string)GetValue(UIDProperty);
            set => SetValue(UIDProperty, value);
        }

        public static readonly DependencyProperty GIDProperty =
            DependencyProperty.Register(
                nameof(GID),
                typeof(string),
                typeof(OnlineModeEntry),
                new PropertyMetadata(string.Empty));

        public string GID
        {
            get => (string)GetValue(GIDProperty);
            set => SetValue(GIDProperty, value);
        }

        private void Enter_Button_Click(object sender, RoutedEventArgs e)
        {
            Debug.WriteLine("Enter Button clicked!");
        }
    }
}
