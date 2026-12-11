using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using NekoUI.Internal;
using NekoUI.Themes.Base;

namespace NekoUI.Themes;

public class NekoThemeBase : Avalonia.Styling.Styles, IResourceNode {

    public static readonly StyledProperty<BaseThemeMode> BaseThemeProperty =
        AvaloniaProperty.Register<NekoThemeBase, BaseThemeMode>(nameof(BaseTheme));

    public static readonly DirectProperty<NekoThemeBase, BaseThemeMode> ActualBaseThemeProperty =
        AvaloniaProperty.RegisterDirect<NekoThemeBase, BaseThemeMode>(
            nameof(ActualBaseTheme),
            o => o.ActualBaseTheme);

    public static readonly DirectProperty<NekoThemeBase, IReadOnlyTheme> CurrentThemeProperty =
        AvaloniaProperty.RegisterDirect<NekoThemeBase, IReadOnlyTheme>(
            nameof(CurrentTheme),
            o => o.CurrentTheme,
            (o, v) => o.CurrentTheme = v);

    private readonly IServiceProvider? _serviceProvider;
    private readonly LightweightSubject<NekoThemeBase> _themeChangedEndSubject = new();
    private IReadOnlyTheme _currentTheme = new ReadOnlyTheme();
    private BaseThemeMode _actualBaseTheme;
    private Task? _currentThemeUpdateTask;

    private IResourceDictionary? _internalResources;
    private bool _isResourcedAccessed;


    private CancellationTokenSource? _themeUpdateCancellationTokenSource;

    /// <summary>
    /// Initializes a new instance of the <see cref="NekoThemeBase"/> class.
    /// </summary>
    /// <param name="serviceProvider">The parent's service provider.</param>
    public NekoThemeBase(IServiceProvider? serviceProvider) {
        _serviceProvider = serviceProvider;
    }

    public BaseThemeMode BaseTheme {
        get => GetValue(BaseThemeProperty);
        set => SetValue(BaseThemeProperty, value);
    }

    public BaseThemeMode ActualBaseTheme {
        get => _actualBaseTheme;
        protected set => SetAndRaise(ActualBaseThemeProperty, ref _actualBaseTheme, value);
    }

    /// <summary>
    /// Get or set current applied theme
    /// </summary>
    public IReadOnlyTheme CurrentTheme {
        get => _currentTheme;
        set {
            var oldTheme = _currentTheme;
            var newTheme = new ReadOnlyTheme(value);

            if (EqualityComparer<IReadOnlyTheme>.Default.Equals(oldTheme, newTheme))
                return;

            _currentTheme = newTheme;
            SetAndRaise(CurrentThemeProperty, ref _currentTheme, newTheme);
            StartUpdatingTheme(oldTheme, newTheme);
            Owner?.NotifyHostedResourcesChanged(ResourcesChangedEventArgs.Create());
        }
    }

    /// <summary>
    /// Gets or sets a dictionary of style resources.
    /// </summary>
    internal IResourceDictionary InternalResources {
        get => _internalResources ?? (Resources = new ResourceDictionary());
        set {
            value = value ?? throw new ArgumentNullException(nameof(InternalResources));

            var currentOwner = Owner;

            if (currentOwner is not null) _internalResources?.RemoveOwner(currentOwner);

            _internalResources = value;

            if (currentOwner is not null) _internalResources.AddOwner(currentOwner);
        }
    }

    public IObservable<IReadOnlyTheme> CurrentThemeChanged => this.GetObservable(CurrentThemeProperty);

    public IObservable<NekoThemeBase> ThemeChangedEndObservable =>
        _themeChangedEndSubject;

    private static IReadOnlyDictionary<string, Func<IReadOnlyTheme, Color>> UpdatableColors =>
        new Dictionary<string, Func<IReadOnlyTheme, Color>> {
            { "NekoPrimaryLightForegroundBrush", theme => theme.PrimaryLight.ForegroundColor },
            { "NekoPrimaryMidForegroundBrush", theme => theme.PrimaryMid.ForegroundColor },
            { "NekoPrimaryForegroundBrush", theme => theme.PrimaryDark.ForegroundColor },
            { "NekoPrimaryLightBrush", theme => theme.PrimaryLight.Color },
            { "NekoPrimaryMidBrush", theme => theme.PrimaryMid.Color },
            { "NekoPrimaryDarkBrush", theme => theme.PrimaryDark.Color },
            { "NekoSecondaryLightForegroundBrush", theme => theme.SecondaryLight.ForegroundColor },
            { "NekoSecondaryMidForegroundBrush", theme => theme.SecondaryMid.ForegroundColor },
            { "NekoSecondaryDarkForegroundBrush", theme => theme.SecondaryDark.ForegroundColor },
            { "NekoSecondaryLightBrush", theme => theme.SecondaryLight.Color },
            { "NekoSecondaryMidBrush", theme => theme.SecondaryMid.Color },
            { "NekoSecondaryDarkBrush", theme => theme.SecondaryDark.Color },
            { "NekoValidationErrorBrush", theme => theme.ValidationError },
            // TODO 4.0 Make ValidationError a ColorPair
            // { "NekoValidationErrorForegroundBrush", theme => theme.ValidationError.ForegroundColor },
            { "NekoThemeBackgroundBrush", theme => theme.Background },
            { "NekoPaperBrush", theme => theme.Paper },
            { "NekoCardBackgroundBrush", theme => theme.CardBackground },
            { "NekoToolBarBackgroundBrush", theme => theme.ToolBarBackground },
            { "NekoBodyBrush", theme => theme.Body },
            { "NekoBodyLightBrush", theme => theme.BodyLight },
            { "NekoColumnHeaderBrush", theme => theme.ColumnHeader },
            { "NekoCheckBoxOffBrush", theme => theme.CheckBoxOff },
            { "NekoCheckBoxDisabledBrush", theme => theme.CheckBoxDisabled },
            { "NekoTextBoxBorderBrush", theme => theme.TextBoxBorder },
            { "NekoDividerBrush", theme => theme.Divider },
            { "NekoSelectionBrush", theme => theme.Selection },
            { "NekoToolForegroundBrush", theme => theme.ToolForeground },
            { "NekoToolBackgroundBrush", theme => theme.ToolBackground },
            { "NekoFlatButtonClickBrush", theme => theme.FlatButtonClick },
            { "NekoFlatButtonRippleBrush", theme => theme.FlatButtonRipple },
            { "NekoToolTipBackgroundBrush", theme => theme.ToolTipBackground },
            { "NekoChipBackgroundBrush", theme => theme.ChipBackground },
            { "NekoSnackbarBackgroundBrush", theme => theme.SnackbarBackground },
            { "NekoSnackbarMouseOverBrush", theme => theme.SnackbarMouseOver },
            { "NekoSnackbarRippleBrush", theme => theme.SnackbarRipple },
            { "NekoTextFieldBoxBackgroundBrush", theme => theme.TextFieldBoxBackground },
            { "NekoTextFieldBoxHoverBackgroundBrush", theme => theme.TextFieldBoxHoverBackground },
            { "NekoTextFieldBoxDisabledBackgroundBrush", theme => theme.TextFieldBoxDisabledBackground },
            { "NekoTextAreaBorderBrush", theme => theme.TextAreaBorder },
            { "NekoTextAreaInactiveBorderBrush", theme => theme.TextAreaInactiveBorder },
            { "NekoDataGridRowHoverBackgroundBrush", theme => theme.DataGridRowHoverBackground },
        };

    bool IResourceNode.TryGetResource(object key, ThemeVariant? theme, out object? value) {
        return TryGetResource(key, theme, out value);
    }

    protected new virtual bool TryGetResource(object key, ThemeVariant? theme, out object? value) {
        if (!_isResourcedAccessed) {
            _isResourcedAccessed = true;
            OnResourcedAccessed();
        }

        if (base.TryGetResource(key, theme, out value)) return true;

        return InternalResources.TryGetResource(key, theme, out value);
    }

    /// <summary>
    /// This event is raised when all brushes is changed.
    /// </summary>
    public event EventHandler? ThemeChangedEnd;

    /// <summary>
    /// This method will be called to get the theme that will be applied at the start of the application. 
    /// </summary>
    /// <remarks>
    /// All elements specified in the App.xaml are already initialized, all properties specified in the markup are assigned.
    /// At this point, avalonia begins to collect and initialize styles and resources.
    /// </remarks>
    /// <returns>
    /// The theme that will be applied initially. <c>null</c> if the theme does not need to be applied initially.
    /// </returns>
    protected virtual ITheme? ProvideInitialTheme() {
        return null;
    }

    private void OnResourcedAccessed() {
        var initialTheme = ProvideInitialTheme();
        AvaloniaXamlLoader.Load(_serviceProvider, this);
        if (initialTheme != null) {
            var newTheme = new ReadOnlyTheme(initialTheme);
            var defaultThemeDictionary = (ResourceDictionary)InternalResources.ThemeDictionaries[ThemeVariant.Default];
            UpdateSolidColorBrush(null, newTheme, defaultThemeDictionary, InvokeImmediately).Wait();
            var oldTheme = _currentTheme;
            _currentTheme = newTheme;
            RaisePropertyChanged(CurrentThemeProperty, oldTheme, newTheme);
        }
    }

    private void StartUpdatingTheme(IReadOnlyTheme oldTheme, IReadOnlyTheme newTheme) {
        Task.Run(async () => {
            _themeUpdateCancellationTokenSource?.Cancel();
            _themeUpdateCancellationTokenSource?.Dispose();

            var currentToken = new CancellationTokenSource();
            _themeUpdateCancellationTokenSource = currentToken;

            if (_currentThemeUpdateTask != null) await _currentThemeUpdateTask;
            if (!currentToken.IsCancellationRequested) {
                // If control is not attached to visual tree (is doesn't have Parent)
                // And we inside a dispatcher thread (since it required for SolidColorBrush creation/changing)
                // We can just invoke all color changes RIGHT NOW ON CURRENT THREAD
                // -------------------------------------------------------------------
                // If we already attached to something (e.g. theme was changed while app is running)
                // We enqueue everything to dispatcher thread
                // Cuz if we execute everything RIGHT NOW on dispatcher thread it will cause lag spike
                // So we changing colors one by one
                Func<Action, DispatcherPriority, Task> contextSync = Owner is null && Dispatcher.UIThread.CheckAccess()
                    ? InvokeImmediately
                    : (action, priority) => Dispatcher.UIThread.InvokeAsync(action, priority).GetTask();
                var defaultThemeDictionary = (ResourceDictionary)InternalResources.ThemeDictionaries[ThemeVariant.Default];
                var task = UpdateSolidColorBrush(oldTheme, newTheme, defaultThemeDictionary, contextSync);

                _currentThemeUpdateTask = task;

                await task.ContinueWith(delegate {
                    ThemeChangedEnd?.Invoke(this, EventArgs.Empty);
                    _themeChangedEndSubject.OnNext(this);
                }, CancellationToken.None);
            }
        });
    }

    private static Task UpdateSolidColorBrush(IReadOnlyTheme? oldTheme, IReadOnlyTheme newTheme, IResourceDictionary resourceDictionary, Func<Action, DispatcherPriority, Task> contextSync) {
        return Task.WhenAll(UpdatableColors.Select(UpdateColorAsync));

        Task UpdateColorAsync(KeyValuePair<string, Func<IReadOnlyTheme, Color>> pair) {
            var oldColor = oldTheme != null ? pair.Value(oldTheme) : (Color?)null;
            var newColor = pair.Value(newTheme);

            if (oldColor == newColor) return Task.CompletedTask;
            return oldColor != null && resourceDictionary.TryGetValue(pair.Key, out var b) && b is SolidColorBrush brush
                ? UpdateBrushAsync()
                : CreateBrushAsync();

            Task UpdateBrushAsync()
                => contextSync(() => {
                    brush.Color = newColor;
                }, DispatcherPriority.Normal);

            Task CreateBrushAsync()
                => contextSync(() => {
                    resourceDictionary[pair.Key] = new SolidColorBrush(newColor) { Transitions = new Transitions { new ColorTransition { Duration = TimeSpan.FromSeconds(0.35), Easing = new SineEaseOut(), Property = SolidColorBrush.ColorProperty } } };
                }, DispatcherPriority.Normal);
        }
    }

    private Task InvokeImmediately(Action action, DispatcherPriority priority = default) {
        action();
        return Task.CompletedTask;
    }
}
