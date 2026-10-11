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
    /// Interaktionslogik für Slider.xaml
    /// </summary>
    public partial class SliderButton : UserControl
    {
        public SliderButton()
        {
            InitializeComponent();
        }

        // Minimaler Wert
        public static readonly DependencyProperty MinValueProperty =
            DependencyProperty.Register(
                nameof(MinValue),
                typeof(double),
                typeof(SliderButton),
                new PropertyMetadata(0.0));

        public double MinValue
        {
            get { return (double)GetValue(MinValueProperty); }
            set { SetValue(MinValueProperty, value); }
        }

        // Maximaler Wert
        public static readonly DependencyProperty MaxValueProperty =
            DependencyProperty.Register(
                nameof(MaxValue),
                typeof(double),
                typeof(SliderButton),
                new PropertyMetadata(100.0));

        public double MaxValue
        {
            get { return (double)GetValue(MaxValueProperty); }
            set { SetValue(MaxValueProperty, value); }
        }

        // Startwert bzw. aktueller Wert
        public static readonly DependencyProperty StartValueProperty =
            DependencyProperty.Register(
                nameof(StartValue),
                typeof(double),
                typeof(SliderButton),
                new PropertyMetadata(0.0));

        public double StartValue
        {
            get => (double)GetValue(StartValueProperty);
            set => SetValue(StartValueProperty, value);
        }

        public static readonly DependencyProperty TickFrequencyProperty =
            DependencyProperty.Register(
                nameof(TickFrequency),
                typeof(double),
                typeof(SliderButton),
                new PropertyMetadata(1.0));

        public double TickFrequency
        {
            get => (double)GetValue(TickFrequencyProperty);
            set => SetValue(TickFrequencyProperty, value);
        }

        public double Value
        {
            get => ValueSlider.Value;
            set => ValueSlider.Value = value;
        }

        private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            Debug.WriteLine(e.NewValue);
            ValueLabel.Content = e.NewValue.ToString("0");
        }

        private void Slider_MouseDown(object sender, MouseButtonEventArgs e)
        {
            Debug.WriteLine("MouseDown");
            ValueCanvas.Visibility = Visibility.Visible;
        }

        private void Slider_MouseUp(object sender, MouseButtonEventArgs e)
        {
            Debug.WriteLine("MouseUp");
            ValueCanvas.Visibility = Visibility.Collapsed;
        }
    }
}
