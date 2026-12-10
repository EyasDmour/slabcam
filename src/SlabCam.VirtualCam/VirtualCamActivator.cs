namespace SlabCam.VirtualCam;

[Guid(VirtualCamProtocol.Clsid)]
[GeneratedComClass]
public sealed partial class VirtualCamActivator : MfAttributesBase, IMFActivate, IDisposable
{
    public VirtualCamActivator()
        : base(nameof(VirtualCamActivator))
    {
        SetDefaultAttributes(Attributes.NativeObject);
    }

    private static void SetDefaultAttributes(IMFAttributes targetAttributes)
    {
        targetAttributes
            .SetUINT32(Constants.MF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES, 1)
            .ThrowOnError();

        targetAttributes
            .SetGUID(Constants.MFT_TRANSFORM_CLSID_Attribute, VirtualCamProtocol.ClsidGuid)
            .ThrowOnError();
    }

    public HRESULT ActivateObject(
        in Guid requestedInterfaceId,
        out nint interfaceOut // ppv
    )
    {
        try
        {
            interfaceOut = 0; // always null on failure paths

            // Only hand out the media source for interfaces it actually implements.
            if (
                requestedInterfaceId == typeof(IRawMFMediaSourceEx).GUID
                || requestedInterfaceId == typeof(IRawMFMediaSource).GUID
                || requestedInterfaceId == typeof(IUnknown).GUID
            )
            {
                var mediaSource = new VirtualCamMediaSource();

                // Copy everything Frame Server stored on the activator
                // (it may have set attributes before calling us) onto the source.
                _ = Attributes.NativeObject.CopyAllItems(mediaSource);
                SetDefaultAttributes(mediaSource);

                // Wrap the managed source in a COM wrapper and look up the requested interface.
                interfaceOut = DirectN.Extensions.Com.ComObject.GetOrCreateComInstance(
                    mediaSource,
                    requestedInterfaceId
                );
                if (interfaceOut != 0)
                {
                    return Constants.S_OK;
                }
            }

            // Unsupported interface, or the wrapper lookup returned null.
            return Constants.E_NOINTERFACE;
        }
        catch (Exception ex)
        {
            interfaceOut = 0;
            return ex.HResult;
        }
    }

    // "Forget the object you created; someone else owns it now." Nothing to do.
    public HRESULT DetachObject()
    {
        return Constants.S_OK;
    }

    // "Shut down the object you created." The source is not tracked here, so nothing to do.
    public HRESULT ShutdownObject()
    {
        return Constants.S_OK;
    }

    public void Dispose()
    {
        DisposeAttributes();
        GC.SuppressFinalize(this);
    }
}
