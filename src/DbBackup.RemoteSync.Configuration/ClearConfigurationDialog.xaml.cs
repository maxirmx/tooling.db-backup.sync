// Copyright (C) 2026 Maxim [maxirmx] Samsonov (www.sw.consulting)
// All rights reserved.

using System.Windows;

namespace DbBackup.RemoteSync.Configuration;

public partial class ClearConfigurationDialog : Window
{
    public ClearConfigurationDialog() => InitializeComponent();

    private void Clear_Click(object sender, RoutedEventArgs eventArgs) => DialogResult = true;
}
