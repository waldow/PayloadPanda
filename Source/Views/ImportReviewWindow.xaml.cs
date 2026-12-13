using System.Windows;
using PayloadPanda.Services;

namespace PayloadPanda.Views;

public partial class ImportReviewWindow : Window
{
    private readonly ImportReview _review;

    private ImportReviewWindow(ImportReview review)
    {
        InitializeComponent();
        _review = review;
        PreviewBox.Text = review.Preview;
        if (Application.Current?.MainWindow is { IsVisible: true } owner)
            Owner = owner;
    }

    public static bool Accept(ImportReview review) =>
        !review.NeedsReview || new ImportReviewWindow(review).ShowDialog() == true;

    private void Strip_Click(object sender, RoutedEventArgs e)
    {
        _review.RemoveScriptsAndPaths();
        DialogResult = true;
    }

    private void Trust_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
