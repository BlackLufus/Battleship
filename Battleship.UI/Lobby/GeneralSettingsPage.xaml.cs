using System;
using System.Collections.Generic;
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
using Battleship.UI.Navi;

namespace Battleship.UI.Lobby
{
    /// <summary>
    /// Interaktionslogik für GeneralSettings.xaml
    /// </summary>
    public partial class GeneralSettingsPage : Page
    {
        private static GeneralSettingsPage? instance;

        private List<(string, object)> darkmode =
        [
            ("Aus", false),
            ("An", true)
        ];

        public List<(string, object)> DarkmodeList
        {
            get { return darkmode; }
            set { darkmode = value; }
        }

        private GeneralSettingsPage()
        {
            InitializeComponent();

            this.DataContext = this;
        }

        public static GeneralSettingsPage get()
        {
            if (instance == null)
            {
                instance = new GeneralSettingsPage();
            }
            return instance;
        }

        private void BackButton_Click(object sender, RoutedEventArgs e)
        {
            Navigation.NavigateBack();
        }
    }
}
