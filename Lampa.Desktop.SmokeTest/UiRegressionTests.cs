using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Lampa.Desktop;
internal static class UiRegressionTests
{
 public static void Run()
 {
  Exception? failure = null;
  var thread = new Thread(() => {
   try {
    var path = @"C:\NotRunning\SavedApplication.exe";
    var picker = new ProcessPickerWindow([path], true);
    var list = (ListBox)picker.FindName("ProcessesList");
    if (!list.Items.Cast<ProcessPickerWindow.ProcessItem>().Any(x => x.Path == path && x.IsSelected)) throw new Exception("Closed app missing");
    typeof(ProcessPickerWindow).GetMethod("Add_Click", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(picker, [picker,new RoutedEventArgs()]);
    if (!picker.SelectedPaths.Contains(path)) throw new Exception("Saving before process load erased selection");
    picker.Measure(new Size(700,800)); picker.Arrange(new Rect(0,0,700,800)); picker.UpdateLayout();
    var bitmap = new RenderTargetBitmap(700,800,96,96,PixelFormats.Pbgra32); bitmap.Render(picker);
    var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
    using var file = File.Create("C:/Projects/LxBox/temp/split-ui-preview.png"); encoder.Save(file);
   } catch(Exception ex) {failure=ex;}
  });
  thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
  if(failure != null) throw failure;
  Console.WriteLine("PASS: closed app displayed and preserved when saving before enumeration; WPF view rendered");
 }
}
