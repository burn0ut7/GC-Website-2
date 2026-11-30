(async () => {
  const status=document.getElementById('storageStatus'), locations=document.getElementById('storageLocations');
  try {
    const data=await get('/api/admin/storage');
    status.textContent=data.status+(data.host?' · '+data.host+':'+data.port+' / '+data.database:'');
    for (const [label,value] of [
      ['Database files',data.directory || 'Ask the database host administrator or managed provider.'],
      ['Database backups',data.backups || 'Choose a protected destination when running the backup.'],
      ['Capture archive',data.archive],['Uploaded maps',data.maps],['Sign-in keys',data.keys]
    ]) {
      const term=document.createElement('dt'),description=document.createElement('dd');
      term.textContent=label;description.textContent=value || 'Unconfigured';
      locations.append(term,description);
    }
  } catch {status.textContent='Storage information unavailable.';}
})();
