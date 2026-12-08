using ImageOrganizer.ViewModel;

using Microsoft.Graphics.Canvas;

using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ImageOrganizer
{
    /// <summary>
    /// Keeps the bitmaps of the most recently used images in video memory.
    /// </summary>
    /// <remarks>
    /// Each cached image has a single bitmap, which lives on the GPU. Windows only moves bitmaps to system memory,
    /// starting with the ones drawn least recently, once video memory is full, so <see cref="MemoryLimit"/>
    /// decides whether the cache stays within video memory or is allowed to spill over.
    /// </remarks>
    public partial class LruBitmapCache : IDisposable
    {
        #region Fields
        // Images are tracked by instance rather than by path, since a file can be renamed while it is cached
        private readonly Dictionary<ImageFile, LinkedListNode<ImageFile>> _cacheMap = new(ReferenceEqualityComparer.Instance);
        private readonly LinkedList<ImageFile> _lruList = new();
        private readonly SemaphoreSlim _loadGate = new(1, 1);
        private readonly CancellationTokenSource _disposalSource = new();

        // Kept separately, since the token cannot be read from the source once the source is disposed
        private readonly CancellationToken _disposalToken;
        private int _capacity;
        private long _memoryLimit;

        // The image that was asked for last, which is the one being shown or about to be
        private ImageFile? _activeImage;
        private ImageFile? _companion;
        private CanvasDevice? _device;
        private bool disposed;
        #endregion

        #region Properties
        /// <summary>
        /// Gets or sets the largest number of images that are kept in the cache.
        /// </summary>
        public int Capacity
        {
            get => _capacity;
            set
            {
                _capacity = value;
                EnforceLimits();
            }
        }

        /// <summary>
        /// Gets or sets the largest total size, in bytes, of the bitmaps that are kept in the cache.
        /// Zero means the size is not limited.
        /// </summary>
        public long MemoryLimit
        {
            get => _memoryLimit;
            set
            {
                _memoryLimit = value;
                EnforceLimits();
            }
        }

        /// <summary>
        /// Gets the total size, in bytes, of the bitmaps in the cache.
        /// </summary>
        public long MemoryUsage
        {
            get
            {
                var usage = 0L;
                foreach (var imageFile in _lruList)
                    usage += imageFile.BitmapSize;
                return usage;
            }
        }

        public int Count => _cacheMap.Count;

        /// <summary>
        /// Gets or sets an image that is used together with the active image, such as one that is drawn over it.
        /// Like the active image, it is not released to make room for other images, whatever the limits are.
        /// </summary>
        /// <remarks>
        /// Setting this does not load the image, which <see cref="LoadCompanionAsync"/> is for.
        /// </remarks>
        public ImageFile? Companion
        {
            get => _companion;
            set
            {
                if (ReferenceEquals(_companion, value))
                    return;

                // The image that was the companion may be all that keeps the cache above its limits
                _companion = value;
                EnforceLimits();
            }
        }
        #endregion

        #region Constructor
        public LruBitmapCache(int capacity, long memoryLimit = 0)
        {
            _disposalToken = _disposalSource.Token;
            Capacity = capacity;
            MemoryLimit = memoryLimit;
        }
        #endregion

        #region Public Methods
        /// <summary>
        /// Loads an image that is needed now, releasing as many of the other images as it takes to fit it.
        /// </summary>
        /// <remarks>
        /// An image that is in the cache already is available straight away,
        /// without waiting for an image that is being loaded at the time.
        /// </remarks>
        /// <returns><see langword="true"/> if the image is available, otherwise <see langword="false"/></returns>
        public async Task<bool> LoadImageAsync(ICanvasResourceCreator resourceCreator, ImageFile imageFile)
        {
            // Noted before anything is waited for, since images do not become available in the order they are asked for
            _activeImage = imageFile;

            // Images are loaded one at a time, and an image that is being loaded ahead can take a while.
            // Waiting for it here would hold up the display of an image that only has to be marked as used.
            if (FindNode(imageFile) is { } cachedNode && imageFile.Bitmap is not null)
            {
                _lruList.Remove(cachedNode);
                _lruList.AddFirst(cachedNode);
                Evict(cachedNode);
                return true;
            }

            await _loadGate.WaitAsync();
            try
            {
                var node = await CacheImageAsync(resourceCreator, imageFile);
                if (node is null)
                    return false;

                // Another image may have been asked for in the meantime. If it is loaded then it is the one being shown,
                // so this image takes the place of the image used just before it rather than displacing it.
                var keep = node;
                if (!ReferenceEquals(_activeImage, imageFile) && _activeImage is { } activeImage && FindNode(activeImage) is { } activeNode)
                {
                    _lruList.Remove(node);
                    _lruList.AddAfter(activeNode, node);
                    keep = activeNode;
                }

                Evict(keep);
                return FindNode(imageFile) is not null;
            }
            finally
            {
                _loadGate.Release();
            }
        }

        /// <summary>
        /// Loads an image that is expected to be needed after <paramref name="activeImage"/>.
        /// Only the images that were used before <paramref name="activeImage"/> are released to fit it,
        /// so the active image and the images already loaded ahead of it are never displaced.
        /// </summary>
        /// <returns>
        /// <see langword="false"/> if the cache has no room left for images ahead of <paramref name="activeImage"/>,
        /// otherwise <see langword="true"/>
        /// </returns>
        public async Task<bool> PreloadImageAsync(ICanvasResourceCreator resourceCreator, ImageFile imageFile, ImageFile activeImage)
        {
            await _loadGate.WaitAsync();
            try
            {
                if (FindNode(activeImage) is null)
                    return false;

                if (FindNode(imageFile) is { } cachedNode)
                {
                    if (imageFile.Bitmap is not null)
                    {
                        // Marked as used, so that the images loaded after this one cannot displace it
                        _lruList.Remove(cachedNode);
                        _lruList.AddFirst(cachedNode);
                        return true;
                    }

                    // The bitmap was released outside of the cache
                    Remove(cachedNode);
                }

                // The size of the image is found first, which is far cheaper than decoding an image there is no room for.
                // An image that cannot be loaded is passed over, since it says nothing about the room that is left.
                // Nothing more can be loaded once the cache is disposed, which is not the same as an image failing to load.
                if (!imageFile.IsReady && await imageFile.MakeReadyAsync(_disposalToken) == false)
                    return !disposed;

                if (FindNode(activeImage) is not { } activeNode || !HasRoomFor(imageFile.RenderedSize, activeNode))
                    return false;

                var node = await CacheImageAsync(resourceCreator, imageFile);
                if (node is null)
                    return !disposed;

                if (FindNode(activeImage) is { } keep)
                {
                    Evict(keep);
                    if (!IsOverLimit(_lruList.Count, MemoryUsage))
                        return true;
                }

                Remove(node);
                return false;
            }
            finally
            {
                _loadGate.Release();
            }
        }

        /// <summary>
        /// Loads the <see cref="Companion"/>, unless it is in the cache already.
        /// Only the images that were used before <paramref name="activeImage"/> are released to fit it.
        /// </summary>
        /// <returns><see langword="true"/> if the companion is available, otherwise <see langword="false"/></returns>
        public async Task<bool> LoadCompanionAsync(ICanvasResourceCreator resourceCreator, ImageFile activeImage)
        {
            await _loadGate.WaitAsync();
            try
            {
                if (_companion is not { } companion)
                    return false;

                var node = await CacheImageAsync(resourceCreator, companion);
                if (node is null)
                    return false;

                // The companion takes the place of the image used just before the active one,
                // which leaves the active image and the images loaded ahead of it where they were
                if (FindNode(activeImage) is { } activeNode && activeNode != node)
                {
                    _lruList.Remove(node);
                    _lruList.AddAfter(activeNode, node);
                    Evict(activeNode);
                }

                return true;
            }
            finally
            {
                _loadGate.Release();
            }
        }

        public void RemoveImage(string path)
        {
            var node = _lruList.First;
            while (node is not null)
            {
                var next = node.Next;
                if (node.Value.Path == path)
                    Remove(node);
                node = next;
            }
        }

        public void ClearCache()
        {
            foreach (var node in _lruList)
                node.ReleaseCache();
            _cacheMap.Clear();
            _lruList.Clear();
            _activeImage = null;
            _companion = null;
            _device?.Trim();
        }
        #endregion

        #region Private Methods
        /// <summary>
        /// Renders an image if it is not in the cache, and makes it the most recently used image.
        /// </summary>
        /// <returns>
        /// The image's place in the cache, or <see langword="null"/> if the image could not be rendered
        /// or the cache has been disposed
        /// </returns>
        private async Task<LinkedListNode<ImageFile>?> CacheImageAsync(ICanvasResourceCreator resourceCreator, ImageFile imageFile)
        {
            if (disposed)
                return null;

            _device = resourceCreator.Device;

            if ((FindNode(imageFile) is null || imageFile.Bitmap is null) &&
                await imageFile.Render(resourceCreator, _disposalToken) == false)
            {
                if (FindNode(imageFile) is { } failedNode)
                    Remove(failedNode);
                return null;
            }

            if (disposed)
                return null;

            // The cache may have changed while the image was rendering, so its place is looked up again
            var node = FindNode(imageFile);
            if (node is null)
            {
                node = new LinkedListNode<ImageFile>(imageFile);
                _cacheMap[imageFile] = node;
            }
            else
            {
                _lruList.Remove(node);
            }

            _lruList.AddFirst(node);
            return node;
        }

        private LinkedListNode<ImageFile>? FindNode(ImageFile imageFile)
        {
            return _cacheMap.GetValueOrDefault(imageFile);
        }

        private bool IsOverLimit(int count, long usage)
        {
            return count > _capacity || (_memoryLimit > 0 && usage > _memoryLimit);
        }

        /// <summary>
        /// Determines whether a bitmap of the given size fits in the cache
        /// once every image used before <paramref name="keep"/> has been released.
        /// </summary>
        private bool HasRoomFor(long size, LinkedListNode<ImageFile> keep)
        {
            var count = _lruList.Count + 1;
            var usage = MemoryUsage + size;
            for (var node = _lruList.Last; node is not null && node != keep; node = node.Previous)
            {
                if (ReferenceEquals(node.Value, _companion))
                    continue;

                count--;
                usage -= node.Value.BitmapSize;
            }

            return !IsOverLimit(count, usage);
        }

        /// <summary>
        /// Releases the least recently used images until the cache is within its limits.
        /// The <see cref="Companion"/> is passed over.
        /// </summary>
        /// <param name="keep">The image at which to stop. It is kept, as are the images used after it</param>
        /// <returns>The number of images that were released</returns>
        private int Evict(LinkedListNode<ImageFile>? keep)
        {
            var evicted = 0;
            var usage = MemoryUsage;
            var node = _lruList.Last;
            while (node is not null && node != keep && IsOverLimit(_lruList.Count, usage))
            {
                var next = node.Previous;
                if (!ReferenceEquals(node.Value, _companion))
                {
                    usage -= node.Value.BitmapSize;
                    Remove(node);
                    evicted++;
                }

                node = next;
            }

            return evicted;
        }

        private void EnforceLimits()
        {
            // The most recently used image is the one being shown, so it is kept whatever the limits are.
            // Trimming returns the memory the device still holds for the released bitmaps straight away.
            if (Evict(_lruList.First) > 0)
                _device?.Trim();
        }

        private void Remove(LinkedListNode<ImageFile> node)
        {
            //Debug.WriteLine($"REMOVED {node.Value.Name}");
            _lruList.Remove(node);
            _cacheMap.Remove(node.Value);
            node.Value.ReleaseCache();
        }
        #endregion

        #region Interface Implementation (IDisposable)
        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!disposed)
            {
                if (disposing)
                {
                    // Loads that are still under way are abandoned. They would otherwise finish after the owner
                    // of the cache is gone, and change images that the user interface may no longer be able to show.
                    _disposalSource.Cancel();
                    ClearCache();
                    _disposalSource.Dispose();
                }

                disposed = true;
            }
        }
        #endregion
    }
}