using FModel.Framework;
using FModel.Services;

namespace FModel.ViewModels.Commands;

/// <summary>Loads a sibling file picked from the tab's own file list (the panel that replaces
/// the raw properties text when "show other files" is toggled on) so you can flip between
/// textures in the same folder without leaving the tab.</summary>
public class PreviewSiblingCommand : ViewModelCommand<TabItem>
{
    private ApplicationViewModel _applicationView => ApplicationService.ApplicationView;
    private ThreadWorkerViewModel _threadWorkerView => ApplicationService.ThreadWorkerView;

    public PreviewSiblingCommand(TabItem contextViewModel) : base(contextViewModel)
    {
    }

    public override async void Execute(TabItem tabViewModel, object parameter)
    {
        if (parameter is not GameFileViewModel file || file.Asset == tabViewModel.Entry) return;

        await _threadWorkerView.Begin(cancellationToken =>
            _applicationView.CUE4Parse.ExtractSelected(cancellationToken, [file.Asset]));
    }
}
