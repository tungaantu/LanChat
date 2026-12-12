using System.Windows;
using System.Windows.Controls;
using LanChat.App.Helpers;
using LanChat.Core.Engine;
using Microsoft.Win32;

namespace LanChat.App.Views;

public partial class SetupWindow : Window
{
    private readonly ChatNode _node;
    private byte[]? _avatar;

    public SetupWindow(ChatNode node)
    {
        _node = node;
        InitializeComponent();
        // Fit small / highly scaled screens (e.g. a laptop at 150 %).
        var zoom = Helpers.Display.AutoZoom();
        Root.LayoutTransform = new System.Windows.Media.ScaleTransform(zoom, zoom);
        Width = 560 * zoom;
        MaxHeight = SystemParameters.WorkArea.Height - 16;
        Loaded += (_, _) =>
        {
            NameBox.Text = Environment.UserName;
            NameBox.SelectAll();
            NameBox.Focus();
        };
    }

    private void Field_Changed(object sender, TextChangedEventArgs e)
    {
        StartButton.IsEnabled = NameBox.Text.Trim().Length > 0 && EmpIdBox.Text.Trim().Length > 0;
        if (_avatar is null) AvatarPreview.Text = NameBox.Text;
        AvatarPreview.Key = NameBox.Text;
    }

    private void Photo_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var dlg = new OpenFileDialog { Filter = "Images|*.jpg;*.jpeg;*.png;*.bmp;*.gif", Title = "Choose a profile photo" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            _avatar = Images.SquareJpeg(dlg.FileName);
            AvatarPreview.Source = Images.From(_avatar, 160);
            PhotoHint.Visibility = Visibility.Collapsed;
            AvatarPreview.Visibility = Visibility.Visible;
            RemovePhoto.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "That image could not be loaded: " + ex.Message, "LanChat");
        }
    }

    private void RemovePhoto_Click(object sender, RoutedEventArgs e)
    {
        _avatar = null;
        AvatarPreview.Source = null;
        AvatarPreview.Text = NameBox.Text;
        PhotoHint.Visibility = Visibility.Visible;
        AvatarPreview.Visibility = Visibility.Collapsed;
        RemovePhoto.Visibility = Visibility.Hidden;
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var emp = EmpIdBox.Text.Trim();
        if (name.Length == 0 || emp.Length == 0) return;
        if (!ViewModels.SettingsVM.IsValidEmpId(emp))
        {
            MessageBox.Show(this, "Use letters, digits and - _ / . only (up to 32) for the employee ID.", "LanChat", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (MessageBox.Show(this, $"Your employee ID is \"{emp}\".\n\nIt can't be changed later. Continue?", "Employee ID",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        try
        {
            _node.CreateProfile(name, DesignationBox.Text, _avatar, EmpIdBox.Text, MobileBox.Text);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Could not create your profile: " + ex.Message, "LanChat", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
