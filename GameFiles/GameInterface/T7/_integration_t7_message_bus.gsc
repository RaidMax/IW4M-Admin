// Made by make_scripts.py. Only for servers behind a Plulocity proxy, others cannot load it
#using scripts\shared\callbacks_shared;

#namespace integration_bus;

function autoexec start()
{
    callback::on_start_gametype( &bus_Init );
}

function bus_Init()
{
    thread bus_Setup();
}

function bus_Setup()
{
    waittillframeend;

    level waittill( level.notifyTypes.sharedFunctionsInitialized );

    bus_UseForBus( level.commonFunctions.getInboundData,  &bus_GetInboundData );
    bus_UseForBus( level.commonFunctions.getOutboundData, &bus_GetOutboundData );
    bus_UseForBus( level.commonFunctions.setInboundData,  &bus_SetInboundData );
    bus_UseForBus( level.commonFunctions.setOutboundData, &bus_SetOutboundData );
    SetDvar( level.commonKeys.busMode, "messages" );
}

function bus_UseForBus( name, method )
{
    level.overrideMethods[name] = method;
    level.busMethods[name]      = method;
}

// messages wait in line, so there is always room for the next one
function bus_GetInboundData( location )
{
    return "";
}

function bus_SetInboundData( location, data )
{
    if ( data != "" )
    {
        plulocity_send( "iw4madmin", data );
    }
}

// undefined if there is none
function bus_GetOutboundData( location )
{
    return plulocity_receive( "iw4madmin" );
}

// it is gone from the line once it has been read
function bus_SetOutboundData( location, data )
{
}
