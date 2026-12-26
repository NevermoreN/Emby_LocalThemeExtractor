using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Emby.Web.GenericEdit.Common;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Controller.Plugins;

namespace LocalThemeExtractor;

public class Plugin : BasePluginSimpleUI<LteOptions>
{
	public static Plugin Instance { get; private set; }

	private readonly IApplicationHost _applicationHost;
	private readonly string _databasePath;

	public override string Name => "Local Theme Extractor";

	public override Guid Id => new Guid("A1B2C3D4-E5F6-7890-ABCD-EF1234567890");

	public override string Description => "Extracts theme songs from local media using Emby's existing intro markers and ffmpeg — no external services required for TV shows.";

	public Plugin(IApplicationHost applicationHost)
		: base(applicationHost)
	{
		Instance = this;
		_applicationHost = applicationHost;
		IApplicationPaths paths = null;
		try
		{
			paths = applicationHost.Resolve<IApplicationPaths>();
		}
		catch
		{
			// Keep plugin construction compatible with hosts that do not expose the
			// application paths resolver during early startup.
		}
		string dataPath = !string.IsNullOrWhiteSpace(paths?.DataPath) ? paths.DataPath : "/config/data";
		_databasePath = Path.Combine(dataPath, "library.db");
	}

	public LteOptions GetCurrentOptions()
	{
		return base.GetOptions();
	}

	protected override LteOptions OnBeforeShowUI(LteOptions options)
	{
		try
		{
			List<LibraryDbHelper.LibraryInfo> libraries = GetLibrariesFromEmby();
			if (libraries.Count == 0)
				libraries = LibraryDbHelper.GetLibraries(_databasePath);
			options.LibraryList = libraries
				.Select(lib => new EditorSelectOption(lib.Id, lib.Name, true, null, null, null, null))
				.ToList();
		}
		catch
		{
			options.LibraryList = new List<EditorSelectOption>();
		}
		return options;
	}

	private List<LibraryDbHelper.LibraryInfo> GetLibrariesFromEmby()
	{
		try
		{
			ILibraryManager libraryManager = null;
			// IApplicationHost exposes the resolver in all supported Emby versions,
			// while keeping the plugin constructor compatible with the existing DI
			// signature.
			libraryManager = _applicationHost.Resolve<ILibraryManager>();
			List<VirtualFolderInfo> folders = libraryManager?.GetVirtualFolders();
			if (folders == null) return new List<LibraryDbHelper.LibraryInfo>();

			return folders
				.Where(folder => !string.IsNullOrWhiteSpace(folder.ItemId)
					&& long.TryParse(folder.ItemId, out _))
				.Select(folder => new LibraryDbHelper.LibraryInfo
				{
					Id = folder.ItemId,
					Name = folder.Name ?? "",
					CollectionType = folder.CollectionType ?? ""
				})
				.OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
				.ToList();
		}
		catch
		{
			return new List<LibraryDbHelper.LibraryInfo>();
		}
	}
}
