using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace FastExplorer
{
    public partial class FileItem : INotifyPropertyChanged
    {
        private ImageSource? _icon;
        private string _glyphIcon = "\uE7C3";
        private string _name = string.Empty;
        private string _fullPath = string.Empty;
        private long _sizeInBytes = -1;
        private string? _formattedSize;
        private DateTime _dateModified;
        private string? _formattedDateModified;
        private string _fileType = string.Empty;
        private bool _isDirectory;
        private bool _isHidden;
        private bool _isReadOnly;
        private bool _isRenaming;
        private string? _renameText;
        private string _originalLocation = string.Empty;
        private DateTime _dateDeleted;
        private string _formattedDateDeleted = "-";
        private bool _isRecycleBinItem;
        private string? _extension;

        public bool HasCustomFolderAttribute { get; set; }

        public string Name
        {
            get => _name;
            set
            {
                if (SetField(ref _name, value))
                {
                    _extension = null;
                    _renameText = null;
                    OnPropertyChanged(nameof(RenameText));
                }
            }
        }

        public string FullPath
        {
            get => _fullPath;
            set => SetField(ref _fullPath, value);
        }

        public string GlyphIcon
        {
            get => _glyphIcon;
            set => SetField(ref _glyphIcon, value);
        }

        public long SizeInBytes
        {
            get => _sizeInBytes;
            set
            {
                if (SetField(ref _sizeInBytes, value))
                {
                    _formattedSize = null;
                    OnPropertyChanged(nameof(FormattedSize));
                }
            }
        }

        public string FormattedSize
        {
            get
            {
                if (_formattedSize == null)
                {
                    _formattedSize = (_isDirectory || _sizeInBytes < 0) ? string.Empty : FormatFileSize(_sizeInBytes);
                }
                return _formattedSize;
            }
            set => SetField(ref _formattedSize, value);
        }

        public DateTime DateModified
        {
            get => _dateModified;
            set
            {
                if (SetField(ref _dateModified, value))
                {
                    _formattedDateModified = null;
                    OnPropertyChanged(nameof(FormattedDateModified));
                    OnPropertyChanged(nameof(DisplayCol2Text));
                }
            }
        }

        public string FormattedDateModified
        {
            get
            {
                if (_formattedDateModified == null)
                {
                    _formattedDateModified = _dateModified == DateTime.MinValue ? "-" : _dateModified.ToString("yyyy/MM/dd HH:mm");
                }
                return _formattedDateModified;
            }
            set
            {
                if (SetField(ref _formattedDateModified, value))
                {
                    OnPropertyChanged(nameof(DisplayCol2Text));
                }
            }
        }

        public string FileType
        {
            get => _fileType;
            set
            {
                if (SetField(ref _fileType, value))
                {
                    OnPropertyChanged(nameof(DisplayCol3Text));
                }
            }
        }

        public string OriginalLocation
        {
            get => _originalLocation;
            set
            {
                if (SetField(ref _originalLocation, value))
                {
                    OnPropertyChanged(nameof(DisplayCol2Text));
                }
            }
        }

        public DateTime DateDeleted
        {
            get => _dateDeleted;
            set
            {
                if (SetField(ref _dateDeleted, value))
                {
                    FormattedDateDeleted = value == DateTime.MinValue ? "-" : value.ToString("yyyy/MM/dd HH:mm");
                    OnPropertyChanged(nameof(DisplayCol3Text));
                }
            }
        }

        public string FormattedDateDeleted
        {
            get => _formattedDateDeleted;
            private set
            {
                if (SetField(ref _formattedDateDeleted, value))
                {
                    OnPropertyChanged(nameof(DisplayCol3Text));
                }
            }
        }

        public bool IsRecycleBinItem
        {
            get => _isRecycleBinItem;
            set
            {
                if (SetField(ref _isRecycleBinItem, value))
                {
                    OnPropertyChanged(nameof(DisplayCol2Text));
                    OnPropertyChanged(nameof(DisplayCol3Text));
                }
            }
        }

        public string DisplayCol2Text => IsRecycleBinItem
            ? (string.IsNullOrEmpty(OriginalLocation) ? FormattedDateModified : OriginalLocation)
            : FormattedDateModified;

        public string DisplayCol3Text => IsRecycleBinItem
            ? (DateDeleted != DateTime.MinValue ? FormattedDateDeleted : FileType)
            : FileType;

        private bool _isDrive;
        private bool _isReparsePoint;

        public bool IsReparsePoint
        {
            get => _isReparsePoint;
            set => SetField(ref _isReparsePoint, value);
        }

        public bool IsDrive
        {
            get => _isDrive;
            set
            {
                if (SetField(ref _isDrive, value))
                {
                    OnPropertyChanged(nameof(DriveSpaceVisibility));
                    OnPropertyChanged(nameof(FileTypeVisibility));
                }
            }
        }

        private double _drivePercent;
        public double DrivePercent
        {
            get => _drivePercent;
            set => SetField(ref _drivePercent, value);
        }

        private string _driveSpaceText = string.Empty;
        public string DriveSpaceText
        {
            get => _driveSpaceText;
            set
            {
                if (SetField(ref _driveSpaceText, value))
                {
                    OnPropertyChanged(nameof(DriveSpaceVisibility));
                    OnPropertyChanged(nameof(FileTypeVisibility));
                }
            }
        }

        public Visibility DriveSpaceVisibility => _isDrive && !string.IsNullOrEmpty(_driveSpaceText) ? Visibility.Visible : Visibility.Collapsed;
        public Visibility FileTypeVisibility => _isDrive && !string.IsNullOrEmpty(_driveSpaceText) ? Visibility.Collapsed : Visibility.Visible;

        public bool IsDirectory
        {
            get => _isDirectory;
            set
            {
                if (SetField(ref _isDirectory, value))
                {
                    if (value)
                    {
                        _formattedSize = string.Empty;
                        OnPropertyChanged(nameof(FormattedSize));
                        GlyphIcon = "\uE8B7";
                    }
                    else
                    {
                        _formattedSize = null;
                        OnPropertyChanged(nameof(FormattedSize));
                        GlyphIcon = "\uE7C3";
                    }
                }
            }
        }

        private bool _isCut;
        public bool IsCut
        {
            get => _isCut;
            set
            {
                if (SetField(ref _isCut, value))
                {
                    OnPropertyChanged(nameof(Opacity));
                }
            }
        }

        public bool IsHidden
        {
            get => _isHidden;
            set
            {
                if (SetField(ref _isHidden, value))
                {
                    OnPropertyChanged(nameof(Opacity));
                }
            }
        }

        public double Opacity
        {
            get
            {
                if (_isCut) return 0.4;
                if (_isHidden) return 0.55;
                return 1.0;
            }
        }

        public bool IsReadOnly
        {
            get => _isReadOnly;
            set => SetField(ref _isReadOnly, value);
        }

        public ImageSource? Icon
        {
            get => _icon;
            set
            {
                if (SetField(ref _icon, value))
                {
                    OnPropertyChanged(nameof(FontIconVisibility));
                    OnPropertyChanged(nameof(ImageIconVisibility));
                }
            }
        }

        private bool _allowThumbnail = true;
        public bool AllowThumbnail
        {
            get => _allowThumbnail;
            set => SetField(ref _allowThumbnail, value);
        }

        public Visibility FontIconVisibility => Visibility.Collapsed;
        public Visibility ImageIconVisibility => string.IsNullOrEmpty(_emojiIcon) ? Visibility.Visible : Visibility.Collapsed;

        private double _itemIconSize = 48;
        public double ItemIconSize
        {
            get => _itemIconSize;
            set => SetField(ref _itemIconSize, value);
        }

        private double _itemWidth = 96;
        public double ItemWidth
        {
            get => _itemWidth;
            set => SetField(ref _itemWidth, value);
        }

        private double _itemHeight = 104;
        public double ItemHeight
        {
            get => _itemHeight;
            set => SetField(ref _itemHeight, value);
        }

        private double _itemFontSize = 11;
        public double ItemFontSize
        {
            get => _itemFontSize;
            set => SetField(ref _itemFontSize, value);
        }

        private double _rowHeight = 34;
        public double RowHeight
        {
            get => _rowHeight;
            set => SetField(ref _rowHeight, value);
        }

        private double _itemSubFontSize = 12;
        public double ItemSubFontSize
        {
            get => _itemSubFontSize;
            set => SetField(ref _itemSubFontSize, value);
        }

        private double _glyphFontSize = 34;
        public double GlyphFontSize
        {
            get => _glyphFontSize;
            set => SetField(ref _glyphFontSize, value);
        }

        public bool IsRenaming
        {
            get => _isRenaming;
            set
            {
                if (SetField(ref _isRenaming, value))
                {
                    if (value) RenameText = _name;
                    OnPropertyChanged(nameof(DisplayNameVisibility));
                    OnPropertyChanged(nameof(RenameBoxVisibility));
                }
            }
        }

        public string RenameText
        {
            get => _renameText ?? _name;
            set => SetField(ref _renameText, value);
        }

        public Visibility DisplayNameVisibility => _isRenaming ? Visibility.Collapsed : Visibility.Visible;
        public Visibility RenameBoxVisibility => _isRenaming ? Visibility.Visible : Visibility.Collapsed;

        private bool _isPinned;
        public bool IsPinned
        {
            get => _isPinned;
            set
            {
                if (SetField(ref _isPinned, value))
                {
                    OnPropertyChanged(nameof(PinIconVisibility));
                }
            }
        }

        private bool _isSeparator;
        public bool IsSeparator
        {
            get => _isSeparator;
            set
            {
                if (SetField(ref _isSeparator, value))
                {
                    OnPropertyChanged(nameof(SeparatorVisibility));
                    OnPropertyChanged(nameof(ItemContentVisibility));
                }
            }
        }

        private string _subtitle = string.Empty;
        public string Subtitle
        {
            get => _subtitle;
            set => SetField(ref _subtitle, value);
        }

        private bool _isExpandable;
        public bool IsExpandable
        {
            get => _isExpandable;
            set
            {
                if (SetField(ref _isExpandable, value))
                {
                    OnPropertyChanged(nameof(ExpandIconVisibility));
                }
            }
        }

        private bool _isExpanded;
        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (SetField(ref _isExpanded, value))
                {
                    OnPropertyChanged(nameof(ExpandIconGlyph));
                }
            }
        }

        public string ExpandIconGlyph => _isExpanded ? "\uE70D" : "\uE76C"; // ChevronDown : ChevronRight
        public Visibility ExpandIconVisibility => _isExpandable ? Visibility.Visible : Visibility.Collapsed;

        private int _indentLevel;
        public int IndentLevel
        {
            get => _indentLevel;
            set
            {
                if (SetField(ref _indentLevel, value))
                {
                    OnPropertyChanged(nameof(IndentMargin));
                }
            }
        }

        public Thickness IndentMargin => _indentLevel > 0 ? new Thickness(_indentLevel * 14, 0, 0, 0) : new Thickness(0);

        public Visibility PinIconVisibility => _isPinned ? Visibility.Visible : Visibility.Collapsed;
        public Visibility SeparatorVisibility => _isSeparator ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ItemContentVisibility => _isSeparator ? Visibility.Collapsed : Visibility.Visible;

        private string _emojiIcon = string.Empty;
        public string EmojiIcon
        {
            get => _emojiIcon;
            set
            {
                if (SetField(ref _emojiIcon, value))
                {
                    OnPropertyChanged(nameof(EmojiIconVisibility));
                    OnPropertyChanged(nameof(ImageIconVisibility));
                }
            }
        }

        public Visibility EmojiIconVisibility => !string.IsNullOrEmpty(_emojiIcon) ? Visibility.Visible : Visibility.Collapsed;

        public static Action<FileItem, bool>? ItemSelectionChanged;
        public static Action? SelectionVisualsCallback;

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (SetField(ref _isSelected, value))
                {
                    OnPropertyChanged(nameof(IsSelectedNullable));
                    ItemSelectionChanged?.Invoke(this, value);
                    SelectionVisualsCallback?.Invoke();
                }
            }
        }

        public bool? IsSelectedNullable
        {
            get => _isSelected;
            set => IsSelected = value == true;
        }

        public void SetIsSelectedSilently(bool value)
        {
            if (SetField(ref _isSelected, value, nameof(IsSelected)))
            {
                OnPropertyChanged(nameof(IsSelectedNullable));
            }
        }

        private static bool _globalShowCheckBoxes;
        public static bool GlobalShowCheckBoxes
        {
            get => _globalShowCheckBoxes;
            set => _globalShowCheckBoxes = value;
        }

        public Visibility CheckBoxVisibility => GlobalShowCheckBoxes ? Visibility.Visible : Visibility.Collapsed;

        public object? Tag { get; set; }
        public string? ShortcutPath { get; set; }

        private string _parentFolderDisplay = string.Empty;
        public string ParentFolderDisplay
        {
            get => _parentFolderDisplay;
            set => SetField(ref _parentFolderDisplay, value);
        }

        private bool _isSearchResultMode;
        public bool IsSearchResultMode
        {
            get => _isSearchResultMode;
            set
            {
                if (SetField(ref _isSearchResultMode, value))
                {
                    OnPropertyChanged(nameof(FolderColumnVisibility));
                    OnPropertyChanged(nameof(RowWidth));
                }
            }
        }

        public Visibility FolderColumnVisibility => _isSearchResultMode ? Visibility.Visible : Visibility.Collapsed;

        public string Extension
        {
            get
            {
                if (_isDirectory) return string.Empty;
                if (_extension == null)
                {
                    int dotIndex = _name.LastIndexOf('.');
                    _extension = dotIndex >= 0 ? _name[dotIndex..].ToLowerInvariant() : string.Empty;
                }
                return _extension;
            }
        }
    }
}
