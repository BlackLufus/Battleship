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
using Battelship.UI.Lobby;
using Battleship.Core.Global;
using Battleship.Core.Network;
using Battleship.UI.Navi;
using Battleship.UI.Resources.Components;

namespace Battleship.UI.Lobby
{
    /// <summary>
    /// Interaktionslogik für GameSettings.xaml
    /// </summary>
    public partial class GameSettingsPage : Page
    {
        private readonly ExchangeHandler? exchangeHandler;

        private static GameSettingsPage? instance;

        // All possible Modes stored in a list
        private List<(string, object)> gameModeList;
        public List<(string, object)> GameModeList
        {
            get { return gameModeList; }
            set { gameModeList = value; }
        }

        // All possible boarder sizes stored in a list
        private List<(string, object)> sizeList = Enumerable
            .Range(5, 26)
            .Select(i => ($"{i}x{i}", (object)i))
            .ToList();
        public List<(string, object)> SizeList
        {
            get { return sizeList; }
            set { sizeList = value; }
        }

        // All possible difficultes stored in a list
        private List<(string, object)> difficultList =
        [
            ("Sehr Leicht", GameSetting.Difficult.VeryEasy),
            ("Leicht", GameSetting.Difficult.Easy),
            ("Mittel", GameSetting.Difficult.Medium),
            ("Schwer", GameSetting.Difficult.Hard),
            ("Sehr schwer", GameSetting.Difficult.VeryHard),
        ];
        public List<(string, object)> DifficultList
        {
            get { return difficultList; }
            set { difficultList = value; }
        }

        private List<(string, object)> hitBonus =
        [
            ("Aus", false),
            ("An", true)
        ];

        public List<(string, object)> HitBonus
        {
            get { return hitBonus; }
            set { hitBonus = value; }
        }

        private List<(string, object)> restrictedArea =
        [
            ("An", true)
        ];

        public List<(string, object)> RestrictedArea
        {
            get { return restrictedArea; }
            set { restrictedArea = value; }
        }

        public static GameSettingsPage Instance
        {
            get
            {
                if (instance == null)
                    instance = new GameSettingsPage();
                return instance;
            }
        }

        public GameSettingsPage()
        {
            // Set game mode to PlayerVsPlayer
            gameModeList =
            [
                ("Normal", GameSetting.Mode.PlayerVsComputer),
                ("Computer", GameSetting.Mode.ComputerVsComputer),
            ];

            InitializeComponent();

            // Setze das DataContext, damit das Binding funktioniert
            this.DataContext = this;
        }

        public GameSettingsPage(ExchangeHandler exchangeHandler)
        {
            // Set exchange handler and all needed handlers
            this.exchangeHandler = exchangeHandler;
            this.exchangeHandler.OnTimeout += HandleTimeout;
            this.exchangeHandler.OnDisconnect += HandleDisconnect;
            this.exchangeHandler.OnSettingsAck += HandleSettingsAck;

            // Set game mode to PlayerVsPlayer
            gameModeList = [
                ("Online", GameSetting.Mode.PlayerVsPlayer),
            ];

            InitializeComponent();

            this.DataContext = this;
        }

        /// <summary>
        /// Handle timemout event
        /// </summary>
        private void HandleTimeout()
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                // Dispose exchange handler
                exchangeHandler?.Close();

                // Show dialog to inform user
                Dialog.Show(
                    Dialog.DialogType.Info,
                    Dialog.ButtonType.Ok,
                    "Timeout",
                    "Dein Gegner antwortet nicht mehr."
                );

                // Navigate back to previous page
                Navigation.NavigateBack();
            });
        }

        /// <summary>
        /// Handle disconnect event
        /// </summary>
        private void HandleDisconnect()
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                // Dispose exchange handler
                exchangeHandler?.Close();

                // Show dialog to inform user
                Dialog.Show(
                    Dialog.DialogType.Info,
                    Dialog.ButtonType.Ok,
                    "Spiel zu Ende",
                    "Dein Gegner hat das Spiel verlassen"
                );

                // Navigate back to previous page
                Navigation.NavigateBack();
            });
        }

        /// <summary>
        /// Handle settings acknowledge event
        /// </summary>
        private void HandleSettingsAck()
        {
            // Return if exchange handler does not exist
            if (exchangeHandler == null)
                return;

            Application.Current.Dispatcher.Invoke(() =>
            {
                // Remove all handlers
                exchangeHandler.OnSettingsAck -= HandleSettingsAck;
                exchangeHandler.OnTimeout -= HandleTimeout;
                exchangeHandler.OnDisconnect -= HandleDisconnect;

                // Apply settings
                ApplySettings();
            });
        }

        /// <summary>
        /// Apply settings
        /// </summary>
        private void ApplySettings()
        {
            Debug.WriteLine("SelectedValue: " + GameMode.SelectedValue);
            Debug.WriteLine("SelectedValue: " + FieldSize.SelectedValue);
            Debug.WriteLine("SelectedValue: " + FieldDifficult.SelectedValue);
            Debug.WriteLine("SelectedValue: " + FieldHitBonus.SelectedValue);
            Debug.WriteLine("SelectedValue: " + FieldRestrictedArea.SelectedValue);
            Debug.WriteLine("SelectedValue: " + BattleshipAmount.Value);
            Debug.WriteLine("SelectedValue: " + CruiserAmount.Value);
            Debug.WriteLine("SelectedValue: " + SubmarineAmount.Value);
            Debug.WriteLine("SelectedValue: " + DestroyerAmount.Value);

            // Navigate to Fleet Manager page
            Navigation.NavigateTo(
                new FleetManagerPage(
                    new GameSetting(
                        (GameSetting.Mode)GameMode.SelectedValue!,
                        (int)FieldSize.SelectedValue!,
                        (GameSetting.Difficult)FieldDifficult.SelectedValue!,
                        (bool)FieldHitBonus.SelectedValue!,
                        (bool)FieldRestrictedArea.SelectedValue!,
                        (int)BattleshipAmount.Value,
                        (int)CruiserAmount.Value,
                        (int)SubmarineAmount.Value,
                        (int)DestroyerAmount.Value
                    ),
                    exchangeHandler
                )
            );
        }

        /// <summary>
        /// Handle back button click
        /// </summary>
        /// <param name="sender">The sender object</param>
        /// <param name="e">The routed event arguments</param>
        private async void BackButton_Click(object sender, RoutedEventArgs e)
        {
            // Send Disconnect and dispose object
            if (exchangeHandler != null)
            {
                await exchangeHandler.SendDisconnect();
                await exchangeHandler.Close();
            }

            // Navigate back to previous page
            Navigation.NavigateBack();
        }

        /// <summary>
        /// Handle apply button click
        /// </summary>
        /// <param name="sender">The sender object</param>
        /// <param name="e">The routed event arguments</param>
        private void ApplyButton_Click(object sender, RoutedEventArgs e)
        {
            // Multiplayer procedure
            if ((GameSetting.Mode)GameMode.SelectedValue! == GameSetting.Mode.PlayerVsPlayer)
            {
                // Send Settings
                exchangeHandler?.SendSettings(
                    (int)FieldSize.SelectedValue!,
                    (bool)FieldHitBonus.SelectedValue!,
                    (bool)FieldRestrictedArea.SelectedValue!,
                    0,
                    (int)BattleshipAmount.Value,
                    (int)CruiserAmount.Value,
                    (int)SubmarineAmount.Value,
                    (int)DestroyerAmount.Value
                );
            }
            // Singleplayer procedure
            else
            {
                // Apply settings
                ApplySettings();
            }
        }
    }
}
